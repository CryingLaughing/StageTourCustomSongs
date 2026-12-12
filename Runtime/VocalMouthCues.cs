using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace StageTourCustomSongs;

// Generate a native STlp track from the imported lead vocals at load time.
// All times are in microseconds, matching the compiled chart.
internal static class VocalMouthCues
{
    // Third section of the STSG header, following the venue and chart.
    internal const int OffsetField = 40;
    internal const int LengthField = 48;
    private const byte Rest = 255;
    private const int MaxEntries = 500000;
    private const int MaxSyllables = 100000;
    private const int MaxWord = 256;
    private const int MaxTextBytes = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // The loader has already validated the STSG wrapper. An authored track
    // always takes priority, and optional animation must never prevent play.
    internal static byte[] GenerateForPlayback(ReadOnlySpan<byte> song, int chartOffset, int chartLength,
        int maxSongBytes, out Exception error)
    {
        error = null;
        if (song.Length < 56 || song.Length >= maxSongBytes
            || BinaryPrimitives.ReadInt64LittleEndian(song[OffsetField..]) != -1
            || BinaryPrimitives.ReadInt64LittleEndian(song[LengthField..]) != 0)
            return null;
        try
        {
            var cues = Generate(song.Slice(chartOffset, chartLength));
            return cues is not null && cues.Length <= maxSongBytes - song.Length ? cues : null;
        }
        catch (Exception invalidTrack)
        {
            error = invalidTrack;
            return null;
        }
    }

    internal static byte[] Generate(ReadOnlySpan<byte> chart)
    {
        if (chart.Length < 20 || !chart[..4].SequenceEqual("STct"u8)
            || BinaryPrimitives.ReadInt32LittleEndian(chart[4..]) != 26110701)
            return null;
        long duration = BinaryPrimitives.ReadInt64LittleEndian(chart[12..]);
        var tracks = chart[20..];
        // Scanner layout: the eighth STtk block is lead vocals.
        for (int i = 0; i <= 7; ++i)
        {
            if (tracks.Length < 8 || !tracks[..4].SequenceEqual("STtk"u8))
                throw new InvalidDataException("Missing compiled track.");
            int size = BinaryPrimitives.ReadInt32LittleEndian(tracks[4..]);
            if ((uint)size > (uint)(tracks.Length - 8))
                throw new InvalidDataException("Invalid compiled track size.");
            var track = tracks.Slice(8, size);
            if (i == 7)
            {
                if (track.IsEmpty) return null;
                var parts = Syllables(track, duration);
                if (parts.Count == 0) return null;
                var output = new Events();
                for (int start = 0; start < parts.Count;)
                {
                    int end = start + 1;
                    while (end < parts.Count && parts[end - 1].Join && parts[end].Phrase == parts[start].Phrase)
                        ++end;
                    EmitWord(parts, start, end, output);
                    start = end;
                }
                return output.Finish();
            }
            tracks = tracks[(8 + size)..];
        }
        return null;
    }

    private ref struct Reader
    {
        private ReadOnlySpan<byte> rest;
        internal bool AtEnd => rest.IsEmpty;
        internal Reader(ReadOnlySpan<byte> data) => rest = data;
        internal ReadOnlySpan<byte> Take(int size)
        {
            if ((uint)size > (uint)rest.Length)
                throw new InvalidDataException("Truncated vocal track.");
            var value = rest[..size];
            rest = rest[size..];
            return value;
        }
        internal int Count(int limit = MaxEntries)
        {
            int n = BinaryPrimitives.ReadInt32LittleEndian(Take(4));
            if ((uint)n > (uint)Math.Min(limit, rest.Length))
                throw new InvalidDataException("Invalid vocal entry count.");
            return n;
        }
        internal int Delta()
        {
            int result = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                byte b = Take(1)[0];
                if (shift == 28 && b > 7) break;
                result |= (b & 127) << shift;
                if (b < 128) return result;
            }
            throw new InvalidDataException("Invalid vocal delta.");
        }
        internal void SkipSeries(bool ranges, bool typed = false)
        {
            for (int left = Count(); left > 0; --left)
            {
                Delta();
                if (ranges) Delta();
                if (typed) Take(1);
            }
        }
    }

    private sealed class Syllable
    {
        internal long Start, End;
        internal int Phrase;
        internal string Text;
        internal bool Join;
    }

    private static List<Syllable> Syllables(ReadOnlySpan<byte> track, long duration)
    {
        var reader = new Reader(track);
        var phrases = new (long Start, long End)[reader.Count(MaxSyllables)];
        long last = 0;
        for (int p = 0; p < phrases.Length; ++p)
        {
            long left = last + reader.Delta();
            last = left + reader.Delta();
            reader.Take(1);
            phrases[p] = (left, last);
        }
        reader.SkipSeries(true, true); // Secondary phrases
        reader.SkipSeries(true);       // Range shifts
        reader.SkipSeries(false);      // Lyric shifts
        reader.SkipSeries(true);       // Power windows
        reader.SkipSeries(true);       // Power phrases
        reader.Take(4);                 // Tuning
        int count = reader.Count(MaxSyllables);
        var lyrics = reader;
        for (int i = 0; i < count; ++i)
        {
            reader.Delta();
            int length = reader.Delta();
            if (length > MaxTextBytes) throw new InvalidDataException("Oversized lyric.");
            reader.Take(length);
        }
        if (reader.Count() != 2 * count)
            throw new InvalidDataException("Expected two vocal pitch points per lyric.");
        var result = new List<Syllable>(count);
        int phrase = 0;
        long time = 0, end = 0;
        bool continues = false;
        var token = new StringBuilder();
        for (int i = 0; i < count; ++i)
        {
            time += lyrics.Delta();
            var text = Utf8.GetString(lyrics.Take(lyrics.Delta())).Trim();
            long start = end + reader.Delta();
            bool onset = (reader.Take(1)[0] & 128) != 0;
            end = start + reader.Delta();
            bool slide = (reader.Take(1)[0] & 128) != 0;
            while (phrase < phrases.Length && start >= phrases[phrase].End) ++phrase;
            if (time != start || !onset || start >= end || end > duration || phrase >= phrases.Length
                || start < phrases[phrase].Start || end > phrases[phrase].End)
                throw new InvalidDataException("Invalid lyric timing.");
            token.Clear();
            bool letters = false;
            foreach (char ch in text)
            {
                if (char.IsLetter(ch)) { token.Append(char.ToLowerInvariant(ch)); letters = true; }
                else if (ch is '\'' or '’') token.Append('\'');
            }
            // A pitch slide continues only the immediately preceding syllable.
            // An unlabelled note must not extend an earlier word across a rest.
            bool extends = text.Length == 0 && continues && result[^1].Phrase == phrase;
            if (letters)
                result.Add(new Syllable { Start = start, End = end, Phrase = phrase, Text = token.ToString(),
                    Join = text[^1] is '-' or '=' });
            else if (extends)
                result[^1].End = end;
            continues = slide && (letters || extends);
        }
        // The scanner writes empty percussion, percussion sounds and key signatures.
        if (reader.Count() != 0 || reader.Count() != 0 || reader.Count() != 0 || !reader.AtEnd)
            throw new InvalidDataException("Unexpected data after the vocal pitch points.");
        return result;
    }

    // IDs 16..20 are vowel glides. ER (22) is a vowel represented by the R pose.
    private static bool IsVowel(byte phone) => phone <= 5 || phone is >= 16 and <= 20 or 22;

    private static void EmitWord(List<Syllable> parts, int first, int limit, Events output)
    {
        var word = new StringBuilder();
        for (int i = first; i < limit && word.Length <= MaxWord; ++i)
            word.Append(parts[i].Text);
        var phones = word.Length <= MaxWord ? LipDictionary.Lookup(word.ToString()) : null;
        int vowels = 0;
        if (phones != null)
            foreach (byte phone in phones)
                if (IsVowel(phone)) ++vowels;
        bool known = vowels == limit - first;
        int from = 0;
        for (int i = first; i < limit; ++i)
        {
            var part = parts[i];
            if (known)
            {
                int nucleus = from;
                while (!IsVowel(phones[nucleus])) ++nucleus;
                int next = nucleus + 1;
                while (next < phones.Length && !IsVowel(phones[next])) ++next;
                int to = next == phones.Length ? next : Math.Max(nucleus + 1, next - 1);
                EmitSounds(part, Edge(phones.AsSpan(from, nucleus - from)), phones[nucleus],
                    Edge(phones.AsSpan(nucleus + 1, to - nucleus - 1)), output);
                from = to;
            }
            else output.Add(part.Start, 13); // Gentle vowel when pronunciation is uncertain.
            if (i + 1 == parts.Count || parts[i + 1].Start - part.End >= 45000 ||
                (parts[i + 1].Phrase != part.Phrase && parts[i + 1].Start > part.End))
                output.Add(part.End, Rest);
        }
    }

    private static byte Edge(ReadOnlySpan<byte> phones)
    {
        // Favour lip closures and other visible consonants in a cluster.
        ReadOnlySpan<byte> priority = stackalloc byte[] {11, 9, 7, 10, 12, 8, 6, 15, 14};
        foreach (byte pose in priority)
            if (phones.Contains(pose)) return pose;
        return Rest;
    }

    private static void EmitSounds(Syllable s, byte onset, byte vowel, byte coda, Events output)
    {
        long len = s.End - s.Start;
        if (len < 85000) onset = coda = Rest;
        else if (len < 148000 && onset != Rest && coda != Rest)
        {
            if (coda == 11 && onset != 11) onset = Rest;
            else coda = Rest;
        }
        long side = Math.Min(58000, len / (onset != Rest && coda != Rest ? 3 : 2));
        if (onset != Rest) output.Add(s.Start, onset);
        byte core = vowel switch { 16 or 19 => 0, 17 => 1, 18 or 20 => 3, 22 => 6, _ => vowel };
        output.Add(s.Start + (onset == Rest ? 0 : side), core);
        if (len >= 255000 && vowel is >= 16 and <= 20)
            output.Add(s.End - (coda == Rest ? 0 : side) - 65000, (byte)(vowel <= 18 ? 5 : 4));
        if (coda != Rest) output.Add(s.End - side, coda);
    }

    private sealed class Events
    {
        private readonly MemoryStream stream = new();
        private int count;
        private long lastTime;
        private byte lastPose = Rest;
        internal Events()
        {
            stream.Write("STlp"u8);
            Span<byte> header = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(header, 26071401);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], 0);
            stream.Write(header);
        }
        internal void Add(long time, byte pose)
        {
            if (lastPose == pose) return;
            long delta = time - lastTime;
            if (count >= MaxEntries || delta < 0 || (count > 0 && delta == 0) || delta > int.MaxValue)
                throw new InvalidDataException("Invalid mouth cue timing or count.");
            while (delta >= 128)
            {
                stream.WriteByte((byte)((delta & 127) | 128));
                delta >>= 7;
            }
            stream.WriteByte((byte)delta);
            stream.WriteByte(pose);
            stream.WriteByte(pose == Rest ? (byte)0 : (byte)255);
            lastPose = pose;
            lastTime = time;
            ++count;
        }
        internal byte[] Finish()
        {
            if (lastPose != Rest || count == 0) return null;
            var result = stream.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), count);
            return result;
        }
    }
}
