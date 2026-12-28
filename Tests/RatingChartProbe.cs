using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using RatingChart = StageTourCustomSongs.CustomSongs.RatingChart;

internal static class RatingChartProbe
{
    // Reuse one deliberately oversized array. Returning foreign or duplicate buffers fails.
    private sealed class Pool : ArrayPool<byte>
    {
        private readonly byte[] storage = new byte[RatingChart.PoolLimit];
        internal int Rents, Returns;

        public override byte[] Rent(int minimumLength)
        {
            Check(minimumLength <= storage.Length && Rents == Returns);
            Rents++;
            return storage;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Check(ReferenceEquals(array, storage) && Rents == Returns + 1);
            Returns++;
        }
    }

    private sealed class Interrupted : MemoryStream
    {
        internal Interrupted(byte[] bytes) : base(bytes) { }

        public override int Read(Span<byte> destination) => Position == 0
            ? base.Read(destination[..7]) : throw new OperationCanceledException();
    }

    private static void Check(bool value)
    {
        if (!value) throw new Exception("Rating chart invariant failed.");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static byte[] Chart(int size = 156)
    {
        byte[] data = new byte[size];
        using var writer = new BinaryWriter(new MemoryStream(data));
        writer.Write("STSG"u8);
        writer.Write(26071401);
        writer.Seek(24, SeekOrigin.Begin);
        writer.Write(56L);
        writer.Write(100L);
        writer.Seek(56, SeekOrigin.Begin);
        writer.Write("STct"u8);
        writer.Write(26110701);
        writer.Write(480);
        writer.Write(1000000L);
        for (int i = 0; i < 10; i++)
        {
            writer.Write("STtk"u8);
            writer.Write(0);
        }
        return data;
    }

    private static void Main()
    {
        var pool = new Pool();
        var data = Chart();
        RatingChart Read(byte[] bytes) => RatingChart.Read(new MemoryStream(bytes), bytes.Length, pool);

        var large = Chart(RatingChart.PoolLimit);
        large.AsSpan(156).Fill(0xAB);
        using (var first = Read(large))
            Check(first.Data.SequenceEqual(large) && pool.Rents == 1 && pool.Returns == 0);

        var shortChart = Read(data);
        Check(shortChart.Length == data.Length && shortChart.Payload.SequenceEqual(data.AsSpan(56)));
        Check(SHA256.HashData(shortChart.Data).SequenceEqual(SHA256.HashData(data)));
        Parallel.For(0, 100, _ => shortChart.Dispose());
        Check(pool.Rents == 2 && pool.Returns == 2);
        Reject<ObjectDisposedException>(() => _ = shortChart.Payload.Length);

        // A section ending in the previous chart's tail must fail even if it fits in the array.
        var stale = data.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(stale.AsSpan(40), data.Length);
        BinaryPrimitives.WriteInt64LittleEndian(stale.AsSpan(48), 1);
        Reject<InvalidDataException>(() => Read(stale));
        Reject<InvalidDataException>(() => Read(data[..^1]));
        Reject<InvalidDataException>(() => Read(new byte[data.Length]));
        Reject<InvalidDataException>(() => RatingChart.Read(new MemoryStream(data), data.Length + 1, pool));
        Reject<EndOfStreamException>(() => RatingChart.Read(new MemoryStream(data) { Position = 2 }, data.Length, pool));
        Reject<OperationCanceledException>(() => RatingChart.Read(new Interrupted(data), data.Length, pool));
        Check(pool.Rents == 7 && pool.Returns == 7);
        using (var retry = Read(data))
            Check(retry.Payload.Length == 100 && retry.Data.SequenceEqual(data));

        using (var borrowed = RatingChart.FromScan(data))
            Check(borrowed.Data.SequenceEqual(data));
        Check(data.SequenceEqual(Chart()));
        using (var medley = Read(Chart(RatingChart.PoolLimit + 1)))
            Check(medley.Payload.Length == 100);
        Reject<InvalidDataException>(() => RatingChart.Read(new MemoryStream(data), long.MaxValue, pool));
        Check(pool.Rents == 8 && pool.Returns == 8);

        // Overlapping menu and Tour reads must not alias one another.
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, data);
            Parallel.For(0, 128, i =>
            {
                using var one = RatingChart.Read(path, data.Length);
                using var two = RatingChart.Read(path, data.Length);
                Check(!one.Data.Overlaps(two.Data) && one.Data.SequenceEqual(two.Data));
            });
            // Exercise the file limit with the real length, not a mismatched expected size.
            using (var file = File.OpenWrite(path))
                file.SetLength(64L * 1024 * 1024 + 1);
            Reject<InvalidDataException>(() => RatingChart.Read(path, new FileInfo(path).Length));
            File.Delete(path);
            Reject<FileNotFoundException>(() => RatingChart.Read(path, data.Length));
        }
        finally { File.Delete(path); }
    }
}
