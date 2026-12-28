using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace StageTourCustomSongs;

public sealed partial class CustomSongs
{
    private const int MaxChartBytes = 64 * 1024 * 1024;

    // Only ratings read from disk own a rental. Live scans retain their original arrays.
    internal sealed class RatingChart : IDisposable
    {
        internal const int PoolLimit = 1024 * 1024;
        private static readonly ArrayPool<byte> Pool = ArrayPool<byte>.Create(PoolLimit, 2);
        private readonly ArrayPool<byte> owner;
        private readonly int length, offset, payloadLength;
        private byte[] bytes;

        private RatingChart(byte[] bytes, int length, ArrayPool<byte> owner)
        {
            (offset, payloadLength) = ValidateChart(bytes.AsSpan(0, length));
            this.bytes = bytes;
            this.length = length;
            this.owner = owner;
        }

        internal static RatingChart FromScan(byte[] bytes) => new(bytes, bytes.Length, null);

        internal static RatingChart Read(string path, long expectedLength)
        {
            using var file = File.OpenRead(path);
            return Read(file, expectedLength, Pool);
        }

        internal static RatingChart Read(Stream file, long expectedLength, ArrayPool<byte> pool)
        {
            if (expectedLength is < 56 or > MaxChartBytes || file.Length != expectedLength)
                throw new InvalidDataException("The cached chart changed or has an unsupported size.");
            int count = (int)expectedLength;
            // Very large medleys are valid but should not stay resident in the pool.
            var owner = count <= PoolLimit ? pool : null;
            var bytes = owner?.Rent(count) ?? new byte[count];
            try
            {
                ReadExactly(file, bytes.AsSpan(0, count));
                return new RatingChart(bytes, count, owner);
            }
            catch
            {
                owner?.Return(bytes);
                throw;
            }
        }

        internal int Length => length;
        internal ReadOnlySpan<byte> Data => (bytes ?? throw new ObjectDisposedException(nameof(RatingChart))).AsSpan(0, length);
        internal ReadOnlySpan<byte> Payload => Data.Slice(offset, payloadLength);

        public void Dispose()
        {
            var released = Interlocked.Exchange(ref bytes, null);
            if (released is not null)
                owner?.Return(released);
        }
    }

    private static void ReadExactly(Stream file, Span<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var count = file.Read(bytes);
            if (count == 0)
                throw new EndOfStreamException("The file ended before all expected bytes were read.");
            bytes = bytes[count..];
        }
    }

    internal static (int Offset, int Length) ValidateChart(ReadOnlySpan<byte> file)
    {
        if (file.Length < 56 || !file[..4].SequenceEqual("STSG"u8) || BinaryPrimitives.ReadUInt32LittleEndian(file[4..]) != 26071401)
            throw new InvalidDataException("chart.stsg is missing the expected STSG header for this build.");

        ReadOnlySpan<byte> chart = default;
        var chartOffset = 0;
        for (var section = 0; section < 3; section++)
        {
            var entry = file[(8 + section * 16)..];
            var start = BinaryPrimitives.ReadInt64LittleEndian(entry);
            var length = BinaryPrimitives.ReadInt64LittleEndian(entry[8..]);
            if (length < 0 || (length > 0 && (start < 56 || start > file.Length || length > file.Length - start)))
                throw new InvalidDataException("chart.stsg contains an out-of-range section.");
            if (section == 1 && length > 0)
            {
                chartOffset = (int)start;
                chart = file.Slice(chartOffset, (int)length);
            }
        }

        if (chart.Length < 20 || !chart[..4].SequenceEqual("STct"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(chart[4..]) != 26110701
            || BinaryPrimitives.ReadInt32LittleEndian(chart[8..]) <= 0
            || BinaryPrimitives.ReadInt64LittleEndian(chart[12..]) <= 0)
            throw new InvalidDataException("The chart has an invalid compiled STct header.");

        var rest = chart[20..];
        for (var track = 0; track < 10; track++)
        {
            if (rest.Length < 8 || !rest[..4].SequenceEqual("STtk"u8))
                throw new InvalidDataException($"Compiled chart track {track + 1} is missing or incomplete.");
            var bytes = BinaryPrimitives.ReadInt32LittleEndian(rest[4..]);
            if (bytes < 0 || bytes > rest.Length - 8)
                throw new InvalidDataException($"Compiled chart track {track + 1} has an invalid size.");
            rest = rest[(8 + bytes)..];
        }
        if (!rest.IsEmpty)
            throw new InvalidDataException("Unexpected data after the ten compiled chart tracks.");
        return (chartOffset, chart.Length);
    }
}
