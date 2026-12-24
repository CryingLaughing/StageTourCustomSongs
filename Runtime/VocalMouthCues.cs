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
    private const int MaxWord = 256;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // The loader has already validated the STSG wrapper. An authored track
    // always takes priority, and optional animation must never prevent play.
    internal static byte[] GenerateForPlayback(ReadOnlySpan<byte> song, int chartOffset, int chartLength,
        int maxSongBytes, out Exception error, byte[] timedLyrics = null)
    {
        error = null;
        if (song.Length < 56 || song.Length >= maxSongBytes
            || BinaryPrimitives.ReadInt64LittleEndian(song[OffsetField..]) != -1
            || BinaryPrimitives.ReadInt64LittleEndian(song[LengthField..]) != 0)
            return null;
        try
        {
            var cues = Generate(song.Slice(chartOffset, chartLength), timedLyrics);
            return cues is not null && cues.Length <= maxSongBytes - song.Length ? cues : null;
        }
        catch (Exception invalidTrack)
        {
            error = invalidTrack;
            return null;
        }
    }

    internal static byte[] Generate(ReadOnlySpan<byte> chart, byte[] timedLyrics = null)
    {
        var vocals = new ImportedVocalReader(chart);
        if (vocals.Count == 0) return vocals.Duration > 0 && vocals.Phrases == null ? timedLyrics : null;
        var parts = Syllables(vocals);
        if (parts.Count == 0) return null;
        return Render(parts);
    }

    internal static byte[] Render(List<Syllable> parts)
    {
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

    internal sealed class Syllable
    {
        internal long Start, End;
        internal int Phrase;
        internal string Text;
        internal bool Join;
    }

    internal static string SpokenText(string text, StringBuilder token)
    {
        token.Clear();
        bool letters = false;
        foreach (char ch in text)
        {
            if (char.IsLetter(ch)) { token.Append(char.ToLowerInvariant(ch)); letters = true; }
            else if (ch is '\'' or '’') token.Append('\'');
        }
        return letters ? token.ToString() : null;
    }

    private static List<Syllable> Syllables(ImportedVocalReader vocals)
    {
        var result = new List<Syllable>(vocals.Count);
        bool continues = false;
        var token = new StringBuilder();
        while (vocals.MoveNext())
        {
            var (start, end, phrase, _, slide) = vocals.Current;
            var text = Utf8.GetString(vocals.Lyric).Trim();
            string word = SpokenText(text, token);
            // A pitch slide continues only the immediately preceding syllable.
            // An unlabelled note must not extend an earlier word across a rest.
            bool extends = text.Length == 0 && continues && result[^1].Phrase == phrase;
            if (word != null)
                result.Add(new Syllable { Start = start, End = end, Phrase = phrase, Text = word,
                    Join = text[^1] is '-' or '=' });
            else if (extends)
                result[^1].End = end;
            continues = slide && (word != null || extends);
        }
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
