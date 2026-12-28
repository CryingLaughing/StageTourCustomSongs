using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Numerics;
using System.Text;

namespace StageTourCustomSongs;

// A logical path like pack.sng\song.ogg is never passed to the OS. Keep the same
// leaf names as loose charts so stem selection, previews and chart priority agree.
// Format v1: https://github.com/mdsitton/SngFileFormat#sng-file-specification
internal sealed class SngPackage
{
    internal sealed record Entry(long Offset, long Length);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Dictionary<string, SngPackage> Active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileStream input;
    private readonly string path;
    private readonly byte[] mask = new byte[512];
    private readonly byte[] ini;
    private int references;
    private MemoryMappedFile mapping;
    private MemoryMappedViewAccessor view;
    private bool triedMapping;
    internal IEnumerable<string> Names => entries.Keys;
    internal long Modified { get; }

    internal static bool IsPackage(string source)
    {
        if (source == null || !source.EndsWith(".sng", StringComparison.OrdinalIgnoreCase)) return false;
        // A live file handle already distinguishes an archive from a loose folder named *.sng.
        lock (Active)
            if (Active.ContainsKey(source)) return true;
        return !Directory.Exists(source);
    }

    internal static string Container(string path)
    {
        if (path == null || !path.Contains(".sng", StringComparison.OrdinalIgnoreCase)) return null;
        string parent = Path.GetDirectoryName(path);
        return IsPackage(parent) ? parent : null;
    }

    // Keep the index and any playback mapping alive across a probe followed by a decoder open.
    // Each actual stream still takes its own lease, so it can outlive this operation.
    internal static Lease Hold(string file) => Container(file) is string package ? Acquire(package) : null;

    internal static Stream Open(string file, bool playback = false)
    {
        var lease = Hold(file);
        if (lease == null) return File.OpenRead(file);
        try
        {
            string name = Path.GetFileName(file);
            if (name.Equals("song.ini", StringComparison.OrdinalIgnoreCase))
            {
                var metadata = new MemoryStream(lease.Source.ini, writable: false);
                lease.Dispose();
                return metadata;
            }
            var entry = lease.Source.Get(name);
            if (playback) lease.Source.TryMap();
            return new EntryStream(lease, entry, playback);
        }
        catch { lease.Dispose(); throw; }
    }

    internal static bool Exists(string file)
    {
        using var lease = Hold(file);
        return lease == null ? File.Exists(file) : lease.Source.entries.ContainsKey(Path.GetFileName(file));
    }

    // One validation pass can span several archives. Acquire only the ones actually
    // checked so optional or excluded stems never trigger an unnecessary open.
    internal sealed class FileChecks : IDisposable
    {
        private Dictionary<string, Lease> leases;
        private bool disposed;

        internal bool Exists(string file)
        {
            if (disposed) throw new ObjectDisposedException(nameof(FileChecks));
            string package = Container(file);
            if (package == null) return File.Exists(file);
            leases ??= new(StringComparer.OrdinalIgnoreCase);
            if (!leases.TryGetValue(package, out var lease))
            {
                try { lease = Acquire(package); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    return false;
                }
                leases.Add(package, lease);
            }
            return lease.Source.entries.ContainsKey(Path.GetFileName(file));
        }

        public void Dispose()
        {
            disposed = true;
            if (leases == null) return;
            foreach (var lease in leases.Values) lease.Dispose();
            leases = null;
        }
    }

    internal Entry Get(string name) => entries.TryGetValue(name, out var entry)
        ? entry : throw new InvalidDataException($"Missing {name} in .sng package. Scan songs again if the package changed.");

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidDataException("Invalid or truncated .sng index.");
    }

    private SngPackage(string path)
    {
        this.path = path;
        var info = new FileInfo(path);
        // FileInfo.Attributes returns all bits set for a missing file. Preserve the
        // actual missing-file or access error instead of reporting a symbolic link.
        var attributes = info.Exists ? info.Attributes : File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked .sng packages are unsupported.");
        Modified = info.LastWriteTimeUtc.Ticks;
        input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            using var reader = new BinaryReader(input, Utf8, leaveOpen: true);
            if (!reader.ReadBytes(6).AsSpan().SequenceEqual("SNGPKG"u8))
                throw new InvalidDataException("Unsupported .sng header. Expected a standard Clone Hero package.");
            if (reader.ReadUInt32() != 1) throw new InvalidDataException("Unsupported .sng version.");
            byte[] key = reader.ReadBytes(16);
            Check(key.Length == 16);
            for (int i = 0; i < mask.Length; i++) mask[i] = (byte)(key[i & 15] ^ i);
            long end = 0;
            int Section()
            {
                long length = reader.ReadInt64();
                Check(length >= 8 && length <= 4 * 1024 * 1024 && length <= input.Length - input.Position);
                end = input.Position + length;
                long count = reader.ReadInt64();
                Check(count >= 0 && count <= 4096);
                return (int)count;
            }
            string Text(int size)
            {
                Check(size >= 0 && size <= end - input.Position);
                string value = Utf8.GetString(reader.ReadBytes(size));
                Check(!value.Contains('\0'));
                return value;
            }

            int tags = Section();
            var metadata = new StringBuilder("[song]\n");
            for (int i = 0; i < tags; ++i)
            {
                string name = Text(reader.ReadInt32()).Trim();
                string value = Text(reader.ReadInt32());
                Check(name.Length > 0 && name.IndexOfAny(new[] { '\r', '\n', '=', ':', '[', ']' }) < 0);
                metadata.Append(name).Append(" = ").Append(value.Replace('\r', ' ').Replace('\n', ' ')).Append('\n');
            }
            ini = Utf8.GetBytes(metadata.ToString());
            Check(input.Position == end);
            int files = Section();
            long start = end + 8;
            var ranges = new List<Entry>(files);
            for (int i = 0; i < files; ++i)
            {
                string name = Text(reader.ReadByte());
                long length = reader.ReadInt64(), offset = reader.ReadInt64();
                Check(name.Length > 0 && !name.Contains('\\') && !name.Contains(':') &&
                    !name.Split('/').Any(s => s is "." or ".." or "") && name.IndexOfAny(new[] { '\r', '\n' }) < 0);
                Check(offset >= start && length >= 0 && length <= input.Length - offset);
                var entry = new Entry(offset, length);
                if (length > 0) ranges.Add(entry);
                // Optional nested assets are never resolved as top-level chart or audio files.
                if (!name.Contains('/') && !name.Equals("song.ini", StringComparison.OrdinalIgnoreCase))
                    Check(entries.TryAdd(name, entry));
            }
            Check(input.Position == end && reader.ReadInt64() == input.Length - start);
            foreach (var range in ranges.OrderBy(r => r.Offset))
            {
                Check(start <= range.Offset);
                start = range.Offset + range.Length;
            }
        }
        catch { input.Dispose(); throw; }
    }

    internal sealed class Lease : IDisposable
    {
        internal SngPackage Source { get; private set; }
        internal Lease(SngPackage source) { Source = source; }
        public void Dispose()
        {
            SngPackage source;
            lock (Active)
            {
                source = Source;
                Source = null;
                if (source == null || --source.references != 0) return;
                Active.Remove(source.path);
            }
            source.Close();
        }
    }

    internal static Lease Acquire(string path)
    {
        // Parse outside the lock so a slow disk never blocks another song's release.
        SngPackage source;
        lock (Active)
            if (Active.TryGetValue(path, out source))
            {
                ++source.references;
                return new Lease(source);
            }
        var candidate = new SngPackage(path);
        lock (Active)
        {
            if (!Active.TryGetValue(path, out source)) Active.Add(path, source = candidate);
            ++source.references;
        }
        if (source != candidate) candidate.Close();
        return new Lease(source);
    }

    private void Close()
    {
        view?.Dispose();
        mapping?.Dispose();
        input.Dispose();
    }

    private void TryMap()
    {
        lock (entries)
        {
            if (triedMapping) return;
            triedMapping = true;
            if (!Environment.Is64BitProcess || path.StartsWith(@"\\", StringComparison.Ordinal)) return;
            try
            {
                mapping = MemoryMappedFile.CreateFromFile(input, null, 0, MemoryMappedFileAccess.Read,
                    HandleInheritability.None, leaveOpen: true);
                view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            }
            catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException
                or ArgumentException or OutOfMemoryException)
            {
                mapping?.Dispose();
                mapping = null;
            }
        }
    }

    // Each decoder owns a cursor. A view stays alive until every stream has closed.
    private sealed class EntryStream : Stream
    {
        private readonly Lease lease;
        private readonly Entry entry;
        private readonly MemoryMappedViewAccessor mapped;
        private long position;
        internal EntryStream(Lease lease, Entry entry, bool playback)
        {
            this.lease = lease;
            this.entry = entry;
            if (playback) mapped = lease.Source.view;
        }
        public override long Length => entry.Length;
        public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
        public override bool CanRead => lease.Source != null;
        public override bool CanSeek => CanRead;
        public override bool CanWrite => false;
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long length) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) lease.Dispose();
            base.Dispose(disposing);
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            long next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(position + offset),
                SeekOrigin.End => checked(Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (next < 0 || next > Length) throw new IOException("Seek outside the .sng entry.");
            return position = next;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override unsafe int Read(Span<byte> buffer)
        {
            var source = lease.Source ?? throw new ObjectDisposedException(nameof(EntryStream));
            int count = (int)Math.Min(buffer.Length, Length - position);
            if (count == 0) return 0;
            buffer = buffer[..count];
            long at = entry.Offset + position;
            if (mapped != null)
            {
                byte* pointer = null;
                var handle = mapped.SafeMemoryMappedViewHandle;
                handle.AcquirePointer(ref pointer);
                try { Copy(new ReadOnlySpan<byte>(pointer + mapped.PointerOffset + at, count), buffer, source.mask); }
                finally { handle.ReleasePointer(); }
            }
            else
            {
                int n = 0;
                while (n < count)
                {
                    int got = RandomAccess.Read(source.input.SafeFileHandle, buffer[n..], at + n);
                    if (got == 0) throw new EndOfStreamException("Truncated .sng entry.");
                    n += got;
                }
                Copy(buffer, buffer, source.mask);
            }
            position += count;
            return count;
        }
        private void Copy(ReadOnlySpan<byte> input, Span<byte> output, byte[] mask)
        {
            int i = 0, width = Vector<byte>.Count;
            for (; i <= input.Length - width; i += width)
                (new Vector<byte>(input.Slice(i, width)) ^ new Vector<byte>(mask, (int)(position + i) & 255))
                    .CopyTo(output.Slice(i, width));
            for (; i < input.Length; ++i) output[i] = (byte)(input[i] ^ mask[(int)(position + i) & 255]);
        }
    }
}
