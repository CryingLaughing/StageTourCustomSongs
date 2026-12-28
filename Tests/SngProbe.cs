using System;
using System.IO;
using System.Text.Json.Nodes;
using StageTourCustomSongs;

internal static class SngProbe
{
    private static SngPackage CurrentIndex(string path)
    {
        using var lease = SngPackage.Acquire(path);
        return lease.Source;
    }

    private static void CheckFiles(string first, string second, string loose, string bad)
    {
        string song = Path.Combine(first, "SONG.wav"), drums = Path.Combine(second, "drums.wav");
        SngPackage a, b;
        using (var checks = new SngPackage.FileChecks())
        {
            if (checks.Exists(Path.Combine(first + ".missing.sng", "song.wav")) ||
                checks.Exists(Path.Combine(first + ".missing", "archive.sng", "song.wav")))
                throw new InvalidOperationException("A missing archive was treated as available.");
            if (!checks.Exists(song) || !checks.Exists(drums) || !checks.Exists(loose))
                throw new InvalidOperationException("Missing a required source.");
            a = CurrentIndex(first);
            b = CurrentIndex(second);
            if (checks.Exists(Path.Combine(second, "song.wav")) || checks.Exists(Path.Combine(first, "drums.wav"))
                || !checks.Exists(song) || !checks.Exists(drums) || a != CurrentIndex(first) || b != CurrentIndex(second))
                throw new InvalidOperationException("The validation pass lost or mixed its archive indexes.");
        }
        if (a == CurrentIndex(first) || b == CurrentIndex(second))
            throw new InvalidOperationException("A validation pass left its index active.");
        try
        {
            using var checks = new SngPackage.FileChecks();
            checks.Exists(song);
            checks.Exists(drums);
            checks.Exists(Path.Combine(bad, "song.wav"));
            throw new InvalidOperationException("A malformed archive was accepted.");
        }
        catch (InvalidDataException) { }
        foreach (var path in new[] { first, second, bad })
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    private static unsafe void CheckCallbacks(string archive)
    {
        var path = Path.Combine(archive, "song.wav");
        using var probe = SngPackage.Hold(path);
        using (var header = SngPackage.Open(path, true))
            if (header.ReadByte() != 'R') throw new InvalidDataException("Missing WAV header.");
        using var first = new SngAudio(path, true);
        using var second = new SngAudio(path, false);
        if (CurrentIndex(archive) != probe.Source) throw new InvalidOperationException("Probe index was replaced.");
        probe.Dispose();
        var a = first.Callbacks();
        var b = second.Callbacks();
        var read = (delegate* unmanaged<IntPtr, byte*, uint, uint*, IntPtr, int>)a.Read;
        byte value;
        uint used;
        if (a.User == b.User || read(a.User, &value, 1, &used, a.User) != 0 || used != 1 || value != 'R')
            throw new InvalidOperationException("The first stream failed after the probe closed.");
        first.Dispose();
        if (read(a.User, &value, 1, &used, a.User) == 0 || used != 0 ||
            read(b.User, &value, 1, &used, b.User) != 0 || used != 1 || value != 'R')
            throw new InvalidOperationException("A cancelled reader interfered with a live stream.");
    }

    private static void Main(string[] args)
    {
        if (args[0] == "checks")
        {
            CheckFiles(args[1], args[2], args[3], args[4]);
            CheckCallbacks(args[1]);
            using (File.Open(args[1], FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            return;
        }
        if (args[0] == "mp3")
        {
            foreach (string path in args[1..])
            {
                try
                {
                    long current = SongImporter.Mp3DurationUs(path);
                    var migration = SongImporter.Mp3MigrationDurationsUs(path);
                    if (migration.Current != current || SongImporter.ManagedDurationUs(path) != current)
                        throw new InvalidOperationException("Migration duration differs.");
                    Console.WriteLine($"{migration.Legacy},{current}");
                }
                catch (InvalidDataException) { Console.WriteLine("damaged"); }
            }
            return;
        }
        if (args[0] == "read")
        {
            string path = Path.Combine(args[1], "song.wav");
            long duration = SongImporter.ManagedDurationUs(path);
            if (duration <= 0 || duration != SongImporter.ManagedDurationUs(args[2]) ||
                SongImporter.ManagedDurationUs(Path.Combine(args[1], "album.png")) != 0)
                throw new InvalidOperationException("Managed duration lookup failed.");
            using var direct = SngPackage.Open(path);
            using var playback = SngPackage.Open(path, true);
            byte[] expected = File.ReadAllBytes(args[2]);
            var bytes = new byte[4097];
            foreach (int offset in new[] { 254, 17, expected.Length - 5, 0, 8192, expected.Length })
            {
                direct.Seek(offset, SeekOrigin.Begin);
                playback.Seek(offset - expected.Length, SeekOrigin.End);
                foreach (var stream in new[] { direct, playback })
                {
                    int count = stream.Read(bytes);
                    if (count != Math.Min(expected.Length - offset, bytes.Length) ||
                        !expected.AsSpan(offset, count).SequenceEqual(bytes.AsSpan(0, count)))
                        throw new InvalidDataException("Read crossed entry boundary or returned different bytes.");
                }
            }
            try { playback.Seek(1, SeekOrigin.End); }
            catch (IOException) { return; }
            throw new InvalidOperationException("Unbounded seek.");
        }
        SongImporter.Scan(args[1], args[1], packet => Console.WriteLine(packet.ToJsonString()),
            () => false, args.Length > 2 ? args[2] : null, null);
    }
}
