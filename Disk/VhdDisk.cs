using System.Text;

namespace MnxDisk;

/// <summary>Fixed/dynamic VHD and relocatable differencing VHD (AVHD) disks.</summary>
internal sealed class VhdDisk : DiskStream {
    private readonly byte[] _footer;
    private readonly uint _kind;
    private readonly uint _blockSize;
    private readonly long _tableOffset;
    private readonly uint[] _blocks = [];
    private readonly int _bitmapBytes;
    private readonly int _bitmapStorage;
    private readonly VhdDisk? _parent;
    internal VhdDisk(string path, bool writable, Action check, HashSet<string>? chain = null, FileStream? image = null) : base(path, writable, check, image) {
        try {
            chain ??= new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (chain.Count >= 16 || !chain.Add(Path.GetFullPath(path))) {
                throw new InvalidDataException("The VHD parent chain is circular or too deep.");
                }
            _footer = ReadPhysical(Image.Length - 512, 512);
            ValidateChecksum(_footer, 64, "conectix"u8);
            if (B32(_footer, 12) != 0x00010000 || (B32(_footer, 8) & ~3U) != 0) {
                throw new NotSupportedException("Unsupported VHD footer version/features.");
                }
            Capacity = checked((long)B64(_footer, 48));
            _kind = B32(_footer, 60);
            DiskId = new Guid(_footer.AsSpan(68, 16));
            if (Capacity < 512 || Capacity % 512 != 0 || Capacity > 2L * 1024 * 1024 * 1024 * 1024) {
                throw new InvalidDataException("The VHD capacity is invalid or exceeds 2 TiB.");
                }
            if (_kind == 2) {
                if (Image.Length != Capacity + 512) { throw new InvalidDataException("The fixed VHD length disagrees with its footer."); }
                return;
                }
            if (_kind != 3 && _kind != 4) { throw new NotSupportedException("Unsupported VHD disk type."); }
            long headerOffset = checked((long)B64(_footer, 16));
            if (headerOffset < 512 || headerOffset % 512 != 0 || headerOffset > Image.Length - 1536) {
                throw new InvalidDataException("Invalid VHD sparse header range.");
                }
            byte[] header = ReadPhysical(headerOffset, 1024);
            ValidateChecksum(header, 36, "cxsparse"u8);
            if (B32(header, 24) != 0x00010000) { throw new NotSupportedException("Unsupported VHD sparse header version."); }
            _tableOffset = checked((long)B64(header, 16));
            uint entries = B32(header, 28);
            _blockSize = B32(header, 32);
            if (!PowerOfTwo(_blockSize) || _blockSize < 512 || _blockSize > 256 * 1024 * 1024 ||
                entries > 4 * 1024 * 1024 || entries < (Capacity + _blockSize - 1) / _blockSize) {
                throw new InvalidDataException("Invalid VHD block geometry.");
                }
            _bitmapBytes = checked((int)((_blockSize / 512 + 7) / 8));
            _bitmapStorage = checked((int)Align(_bitmapBytes, 512));
            long tableBytes = Align(entries * 4L, 512);
            if (_tableOffset < 512 || _tableOffset % 512 != 0 || _tableOffset > Image.Length - 512 - tableBytes ||
                _tableOffset < headerOffset + 1024 && _tableOffset + tableBytes > headerOffset) {
                throw new InvalidDataException("VHD allocation table overlaps its header/footer.");
                }
            List<(long Start, long End)> allocations = new List<(long, long)> {
                (0, 512), (headerOffset, headerOffset + 1024), (_tableOffset, _tableOffset + tableBytes), (Image.Length - 512, Image.Length)
                };
            for (int locator = 0; locator < 8; locator++) {
                int item = 576 + locator * 24;
                uint locatorLength = B32(header, item + 8);
                if (locatorLength == 0) { continue; }
                long locatorOffset = checked((long)B64(header, item + 16));
                if (locatorLength > 32768 || locatorOffset < 512 || locatorOffset % 512 != 0 || locatorOffset > Image.Length - 512 - Align(locatorLength, 512)) {
                    throw new InvalidDataException("Invalid VHD parent locator allocation.");
                    }
                allocations.Add((locatorOffset, locatorOffset + Align(locatorLength, 512)));
                }
            byte[] table = ReadPhysical(_tableOffset, checked((int)entries * 4));
            _blocks = new uint[entries];
            for (int index = 0; index < _blocks.Length; index++) {
                _blocks[index] = B32(table, index * 4);
                if (_blocks[index] != uint.MaxValue) {
                    check();
                    long offset = _blocks[index] * 512L;
                    allocations.Add((offset, checked(offset + _bitmapStorage + _blockSize)));
                    if (offset < _tableOffset + table.Length || offset > Image.Length - 512 - _bitmapStorage - _blockSize) {
                        throw new InvalidDataException("A VHD block overlaps metadata or is truncated.");
                        }
                    }
                }
            allocations.Sort((left, right) => left.Start.CompareTo(right.Start));
            for (int allocation = 1; allocation < allocations.Count; allocation++) {
                if (allocations[allocation].Start < allocations[allocation - 1].End) {
                    throw new InvalidDataException("VHD data or metadata allocations overlap.");
                    }
                }
            if (_kind == 4) {
                string parentPath = FindParent(path, header);
                _parent = new VhdDisk(parentPath, false, check, chain);
                if (_parent.DiskId != new Guid(header.AsSpan(40, 16)) || _parent.Length != Capacity) {
                    throw new InvalidDataException("The differencing VHD parent identity or size does not match.");
                    }
                }
            }
        catch {
            _parent?.Dispose();
            base.Dispose(true);
            throw;
            }
        }

    private string FindParent(string path, byte[] header) {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        for (int index = 0; index < 8; index++) {
            int entry = 576 + index * 24;
            if (!header.AsSpan(entry, 4).SequenceEqual("W2ru"u8)) { continue; }
            uint length = B32(header, entry + 8);
            if (length == 0 || length > 32768 || length % 2 != 0) { throw new InvalidDataException("Invalid VHD parent locator length."); }
            byte[] encoded = ReadPhysical(checked((long)B64(header, entry + 16)), (int)length);
            string relative = Encoding.Unicode.GetString(encoded).TrimEnd('\0').Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(relative) || relative.StartsWith("//", StringComparison.Ordinal) || relative.Contains(':')) {
                throw new NotSupportedException("Only relative local VHD parent locators are supported.");
                }
            string candidate = Path.GetFullPath(relative, directory);
            if (File.Exists(candidate)) { return candidate; }
            }
        string name = Encoding.BigEndianUnicode.GetString(header, 64, 512).TrimEnd('\0').Replace('\\', '/');
        string fallback = Path.Combine(directory, Path.GetFileName(name));
        if (File.Exists(fallback)) { return fallback; }
        throw new FileNotFoundException("The VHD parent is unavailable; place the referenced parent beside the differencing disk.");
        }

    protected override void ReadVirtual(long offset, Span<byte> destination) {
        if (_kind == 2) { ReadPhysical(offset, destination); return; }
        Span<byte> bits = stackalloc byte[1];
        while (!destination.IsEmpty) {
            Check();
            int block = checked((int)(offset / _blockSize));
            int within = checked((int)(offset % _blockSize));
            int count = Math.Min(destination.Length, 512 - within % 512);
            uint allocated = _blocks[block];
            bool present = false;
            long blockOffset = allocated * 512L;
            if (allocated != uint.MaxValue) {
                ReadPhysical(blockOffset + within / 512 / 8, bits);
                present = (bits[0] & (0x80 >> (within / 512 % 8))) != 0;
                }
            if (present) {
                ReadPhysical(blockOffset + _bitmapStorage + within, destination.Slice(0, count));
                }
            else if (_parent is not null) {
                _parent.Position = offset;
                _parent.ReadExactly(destination.Slice(0, count));
                }
            else { destination.Slice(0, count).Clear(); }
            destination = destination.Slice(count);
            offset += count;
            }
        }

    protected override void WriteVirtual(long offset, ReadOnlySpan<byte> source) {
        if (_kind == 2) { WritePhysical(offset, source); return; }
        while (!source.IsEmpty) {
            Check();
            int block = checked((int)(offset / _blockSize));
            int within = checked((int)(offset % _blockSize));
            int count = Math.Min(source.Length, checked((int)_blockSize) - within);
            long physical = EnsureCompleteBlock(block);
            WritePhysical(physical + _bitmapStorage + within, source.Slice(0, count));
            offset += count;
            source = source.Slice(count);
            }
        }

    private long EnsureCompleteBlock(int block) {
        uint entry = _blocks[block];
        if (entry != uint.MaxValue) {
            byte[] oldBitmap = ReadPhysical(entry * 512L, _bitmapBytes);
            if (oldBitmap.AsSpan().IndexOfAnyExcept((byte)255) < 0) { return entry * 512L; }
            }
        // A staged edit promotes a partial block by copying its logical data.
        // Its old bitmap stays active until the replacement block is complete.
        long physical = Align(Image.Length - 512, 512);
        long end = checked(physical + _bitmapStorage + _blockSize);
        Image.SetLength(end + 512);
        WritePhysical(end, _footer);
        byte[] buffer = new byte[65536];
        long virtualStart = (long)block * _blockSize;
        for (long cursor = 0; cursor < _blockSize; cursor += buffer.Length) {
            Check();
            int count = (int)Math.Min(buffer.Length, _blockSize - cursor);
            buffer.AsSpan(0, count).Clear();
            int readable = (int)Math.Min(count, Math.Max(0, Capacity - virtualStart - cursor));
            if (readable > 0) { ReadVirtual(virtualStart + cursor, buffer.AsSpan(0, readable)); }
            WritePhysical(physical + _bitmapStorage + cursor, buffer.AsSpan(0, count));
            }
        byte[] bitmap = new byte[_bitmapStorage];
        bitmap.AsSpan(0, _bitmapBytes).Fill(255);
        WritePhysical(physical, bitmap);
        _blocks[block] = checked((uint)(physical / 512));
        byte[] tableEntry = new byte[4];
        Big32(tableEntry, 0, _blocks[block]);
        WritePhysical(_tableOffset + block * 4L, tableEntry);
        return physical;
        }

    internal static void Create(Stream output, long capacity) {
        if (capacity < 1024 * 1024 || capacity % 512 != 0 || capacity > 2L * 1024 * 1024 * 1024 * 1024) {
            throw new ArgumentOutOfRangeException(nameof(capacity));
            }
        const uint blockSize = 2 * 1024 * 1024;
        uint blocks = checked((uint)((capacity + blockSize - 1) / blockSize));
        byte[] footer = new byte[512];
        "conectix"u8.CopyTo(footer);
        Big32(footer, 8, 2); Big32(footer, 12, 0x00010000); Big64(footer, 16, 512);
        Big32(footer, 24, checked((uint)(DateTime.UtcNow - new DateTime(2000, 1, 1)).TotalSeconds));
        "MNX "u8.CopyTo(footer.AsSpan(28)); Big32(footer, 32, 0x00010000); "Wi2k"u8.CopyTo(footer.AsSpan(36));
        Big64(footer, 40, (ulong)capacity); Big64(footer, 48, (ulong)capacity);
        uint cylinders = (uint)Math.Min(65535, capacity / (512 * 16 * 63));
        Big32(footer, 56, (cylinders << 16) | (16 << 8) | 63); Big32(footer, 60, 3);
        Guid.NewGuid().TryWriteBytes(footer.AsSpan(68, 16)); SetChecksum(footer, 64);
        byte[] header = new byte[1024];
        "cxsparse"u8.CopyTo(header); Big64(header, 8, ulong.MaxValue); Big64(header, 16, 1536);
        Big32(header, 24, 0x00010000); Big32(header, 28, blocks); Big32(header, 32, blockSize); SetChecksum(header, 36);
        output.Write(footer); output.Write(header);
        byte[] table = new byte[checked((int)Align(blocks * 4L, 512))]; table.AsSpan().Fill(255);
        output.Write(table); output.Write(footer);
        }

    private static void ValidateChecksum(byte[] bytes, int checksumOffset, ReadOnlySpan<byte> signature) {
        if (!bytes.AsSpan().StartsWith(signature)) { throw new InvalidDataException("Invalid VHD metadata signature."); }
        uint expected = B32(bytes, checksumOffset);
        byte[] copy = (byte[])bytes.Clone(); SetChecksum(copy, checksumOffset);
        if (B32(copy, checksumOffset) != expected) { throw new InvalidDataException("VHD metadata checksum mismatch."); }
        }
    private static void SetChecksum(byte[] bytes, int offset) {
        bytes.AsSpan(offset, 4).Clear();
        uint sum = 0; foreach (byte value in bytes) { sum += value; }
        Big32(bytes, offset, ~sum);
        }
    protected override void Dispose(bool disposing) {
        if (disposing) { _parent?.Dispose(); }
        base.Dispose(disposing);
        }
    }
