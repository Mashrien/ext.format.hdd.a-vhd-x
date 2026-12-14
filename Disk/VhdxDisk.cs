using System.Buffers.Binary;
using System.Text;

namespace MnxDisk;

/// <summary>VHDX sector mapping. Edits run on a private staged copy, never a mounted disk.</summary>
internal sealed class VhdxDisk : DiskStream {
    private const long MiB = 1024 * 1024;
    private static readonly Guid BatGuid = new Guid("2dc27766-f623-4200-9d64-115e9bfd4a08");
    private static readonly Guid MetadataGuid = new Guid("8b7ca206-4790-4b9a-b8fe-575f050f886e");
    private static readonly Guid ParametersGuid = new Guid("caa16737-fa36-4d43-b3b6-33f0aa44e76b");
    private static readonly Guid SizeGuid = new Guid("2fa54224-cd1b-4876-b211-5dbed83bf4b8");
    private static readonly Guid LogicalGuid = new Guid("8141bf1d-a96f-4709-ba47-f233a8faab5f");
    private static readonly Guid PhysicalGuid = new Guid("cda348c7-445d-4471-9cc9-e9885251c556");
    private static readonly Guid Page83Guid = new Guid("beca12ab-b2e6-4523-93ef-c309e000c746");
    private static readonly Guid ParentGuid = new Guid("a8d35f2d-b30b-454d-abf7-d3d84834ab0c");
    private readonly byte[] _header;
    private readonly uint _blockSize;
    private readonly uint _sectorSize;
    private readonly long _batOffset;
    private readonly ulong[] _bat;
    private readonly long _chunkRatio;
    private readonly VhdxDisk? _parent;
    private bool _changed;
    internal VhdxDisk(string path, bool writable, Action check, HashSet<string>? chain = null, FileStream? image = null) : base(path, writable, check, image) {
        try {
            chain ??= new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (chain.Count >= 16 || !chain.Add(Path.GetFullPath(path))) {
                throw new InvalidDataException("The VHDX parent chain is circular or too deep.");
                }
            if (!ReadPhysical(0, 8).AsSpan().SequenceEqual("vhdxfile"u8)) { throw new InvalidDataException("No VHDX signature."); }
            byte[] first = ReadPhysical(65536, 4096);
            byte[] second = ReadPhysical(131072, 4096);
            bool firstValid = ValidChecksum(first, "head"u8);
            bool secondValid = ValidChecksum(second, "head"u8);
            if (!firstValid && !secondValid) { throw new InvalidDataException("Both VHDX headers are corrupt."); }
            _header = firstValid && (!secondValid || U64(first, 8) > U64(second, 8)) ? first : second;
            if (BinaryPrimitives.ReadUInt16LittleEndian(_header.AsSpan(66)) != 1) { throw new NotSupportedException("Unsupported VHDX version."); }
            if (new Guid(_header.AsSpan(48, 16)) != Guid.Empty) {
                throw new NotSupportedException("This VHDX has an active recovery log. Shut down or repair it with its virtual machine software first.");
                }
            uint logLength = U32(_header, 68);
            long logOffset = checked((long)U64(_header, 72));
            if (BinaryPrimitives.ReadUInt16LittleEndian(_header.AsSpan(64)) != 0 || logLength < MiB || logLength % MiB != 0 ||
                logOffset < MiB || logOffset % MiB != 0 || logOffset > Image.Length - logLength) {
                throw new InvalidDataException("Invalid VHDX recovery-log range/version.");
                }
            List<(long Start, long End)> allocations = new List<(long, long)> { (0, MiB), (logOffset, logOffset + logLength) };
            DiskId = new Guid(_header.AsSpan(32, 16));
            byte[] regions = ReadPhysical(196608, 65536);
            if (!ValidChecksum(regions, "regi"u8)) { regions = ReadPhysical(262144, 65536); }
            if (!ValidChecksum(regions, "regi"u8) || U32(regions, 8) > 2047) { throw new InvalidDataException("Invalid VHDX region table."); }
            Dictionary<Guid, (long Offset, uint Length)> locations = new Dictionary<Guid, (long, uint)>();
            for (int index = 0; index < U32(regions, 8); index++) {
                int position = 16 + index * 32;
                Guid id = new Guid(regions.AsSpan(position, 16));
                long offset = checked((long)U64(regions, position + 16));
                uint length = U32(regions, position + 24);
                if (offset < MiB || offset % MiB != 0 || length == 0 || length % MiB != 0 || offset > Image.Length - length) {
                    throw new InvalidDataException("Invalid VHDX region range.");
                    }
                if (id != BatGuid && id != MetadataGuid && (U32(regions, position + 28) & 1) != 0) {
                    throw new NotSupportedException("A required VHDX region is not supported.");
                    }
                allocations.Add((offset, checked(offset + length)));
                if (!locations.TryAdd(id, (offset, length))) { throw new InvalidDataException("Duplicate VHDX region."); }
                }
            if (!locations.TryGetValue(BatGuid, out (long Offset, uint Length) bat) ||
                !locations.TryGetValue(MetadataGuid, out (long Offset, uint Length) metadata)) {
                throw new InvalidDataException("VHDX metadata or BAT region is missing.");
                }
            if (bat.Offset < metadata.Offset + metadata.Length && metadata.Offset < bat.Offset + bat.Length) {
                throw new InvalidDataException("VHDX metadata regions overlap.");
                }
            _batOffset = bat.Offset;
            Dictionary<Guid, byte[]> items = ReadMetadata(metadata.Offset, metadata.Length);
            byte[] parameters = Required(items, ParametersGuid, 8);
            _blockSize = U32(parameters, 0);
            bool hasParent = (U32(parameters, 4) & 2) != 0;
            if ((U32(parameters, 4) & ~3U) != 0) { throw new NotSupportedException("Unsupported VHDX file parameters."); }
            uint physicalSector = U32(Required(items, PhysicalGuid, 4), 0);
            if (physicalSector is not 512 and not 4096) { throw new InvalidDataException("Invalid VHDX physical sector size."); }
            Required(items, Page83Guid, 16);
            Capacity = checked((long)U64(Required(items, SizeGuid, 8), 0));
            _sectorSize = U32(Required(items, LogicalGuid, 4), 0);
            if (!PowerOfTwo(_blockSize) || _blockSize < MiB || _blockSize > 256 * MiB ||
                (_sectorSize != 512 && _sectorSize != 4096) || Capacity < _sectorSize || Capacity > 64L * 1024 * 1024 * 1024 * 1024 || Capacity % _sectorSize != 0) {
                throw new InvalidDataException("Invalid VHDX block/sector geometry.");
                }
            _chunkRatio = (1L << 23) * _sectorSize / _blockSize;
            long blocks = checked((Capacity + _blockSize - 1) / _blockSize);
            long requiredEntries = checked(blocks + (blocks - 1) / _chunkRatio);
            if (hasParent) { requiredEntries = checked((blocks + _chunkRatio - 1) / _chunkRatio * (_chunkRatio + 1)); }
            if (requiredEntries > 8 * MiB || requiredEntries * 8 > bat.Length) { throw new NotSupportedException("The VHDX allocation table exceeds the supported limit."); }
            byte[] table = ReadPhysical(bat.Offset, checked((int)requiredEntries * 8));
            _bat = new ulong[requiredEntries];
            for (int index = 0; index < _bat.Length; index++) {
                check();
                ulong value = U64(table, index * 8);
                _bat[index] = value;
                uint state = (uint)(value & 7);
                if ((value & 0x000ffff8) != 0 || state is 4 or 5) { throw new InvalidDataException("Invalid VHDX BAT flags."); }
                bool isBitmap = (index + 1L) % (_chunkRatio + 1) == 0;
                if (isBitmap && state is not 0 and not 6 || state == 7 && !hasParent) {
                    throw new InvalidDataException("Invalid VHDX bitmap/partial-block state.");
                    }
                if (state == 6 || state == 7) {
                    long offset = checked((long)(value & 0xfffffffffff00000));
                    long extent = isBitmap ? MiB : _blockSize;
                    allocations.Add((offset, checked(offset + extent)));
                    if (offset < MiB || offset > Image.Length - extent ||
                        (offset < bat.Offset + bat.Length && offset + extent > bat.Offset) ||
                        (offset < metadata.Offset + metadata.Length && offset + extent > metadata.Offset)) {
                        throw new InvalidDataException("A VHDX block overlaps metadata or lies outside the container.");
                        }
                    }
                }
            allocations.Sort((left, right) => left.Start.CompareTo(right.Start));
            for (int index = 1; index < allocations.Count; index++) {
                if (allocations[index].Start < allocations[index - 1].End) { throw new InvalidDataException("VHDX data or metadata allocations overlap."); }
                }
            if (hasParent) {
                Dictionary<string, string> locator = ReadParent(Required(items, ParentGuid, -1));
                if (!locator.TryGetValue("relative_path", out string? relative) || !locator.TryGetValue("parent_linkage", out string? identity)) {
                    throw new NotSupportedException("A relocatable VHDX parent locator is required.");
                    }
                string localRelative = relative.Replace('\\', Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(localRelative) || localRelative.Contains(':')) {
                    throw new NotSupportedException("Only relative local VHDX parent locators are supported.");
                    }
                string parentPath = Path.GetFullPath(localRelative, Path.GetDirectoryName(Path.GetFullPath(path))!);
                _parent = new VhdxDisk(parentPath, false, check, chain);
                if (_parent.DiskId != Guid.Parse(identity) || _parent.Length != Capacity || _parent._sectorSize != _sectorSize) {
                    throw new InvalidDataException("The VHDX parent identity or capacity does not match.");
                    }
                }
            }
        catch {
            _parent?.Dispose(); base.Dispose(true); throw;
            }
        }

    private Dictionary<Guid, byte[]> ReadMetadata(long offset, uint regionLength) {
        byte[] table = ReadPhysical(offset, 65536);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(10));
        if (!table.AsSpan(0, 8).SequenceEqual("metadata"u8) || count > 2047) { throw new InvalidDataException("Invalid VHDX metadata table."); }
        Dictionary<Guid, byte[]> items = new Dictionary<Guid, byte[]>();
        List<(long Start, long End)> ranges = new List<(long, long)>();
        long totalBytes = 0;
        for (int index = 0; index < count; index++) {
            int entry = 32 + index * 32;
            Guid id = new Guid(table.AsSpan(entry, 16));
            uint start = U32(table, entry + 16);
            uint length = U32(table, entry + 20);
            if (start < 65536 || length > MiB || start > regionLength || length > regionLength - start) {
                throw new InvalidDataException("Invalid VHDX metadata item range.");
                }
            if (id != ParametersGuid && id != SizeGuid && id != LogicalGuid && id != PhysicalGuid && id != Page83Guid && id != ParentGuid &&
                (U32(table, entry + 24) & 4) != 0) { throw new NotSupportedException("A required VHDX metadata item is not supported."); }
            if ((U32(table, entry + 24) & ~7U) != 0) { throw new InvalidDataException("Invalid VHDX metadata flags."); }
            totalBytes += length;
            if (totalBytes > 16 * MiB) { throw new InvalidDataException("VHDX metadata exceeds its bounded memory limit."); }
            ranges.Add((start, start + (long)length));
            if (!items.TryAdd(id, ReadPhysical(offset + start, checked((int)length)))) { throw new InvalidDataException("Duplicate VHDX metadata item."); }
            }
        ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
        for (int index = 1; index < ranges.Count; index++) {
            if (ranges[index].Start < ranges[index - 1].End) { throw new InvalidDataException("VHDX metadata items overlap."); }
            }
        return items;
        }
    private static byte[] Required(Dictionary<Guid, byte[]> items, Guid id, int length) {
        if (!items.TryGetValue(id, out byte[]? value) || (length >= 0 && value.Length != length)) { throw new InvalidDataException("Missing or invalid VHDX metadata item: " + id); }
        return value;
        }
    private static Dictionary<string, string> ReadParent(byte[] data) {
        if (data.Length < 20 || new Guid(data.AsSpan(0, 16)) != new Guid("b04aefb7-d19e-4a81-b789-25b8e9445913")) {
            throw new InvalidDataException("Invalid VHDX parent locator.");
            }
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(18));
        if (count > (data.Length - 20) / 12) { throw new InvalidDataException("Truncated parent locator."); }
        Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int index = 0; index < count; index++) {
            int entry = 20 + index * 12;
            int keyOffset = checked((int)U32(data, entry));
            int valueOffset = checked((int)U32(data, entry + 4));
            int keyLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(entry + 8));
            int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(entry + 10));
            if ((keyLength | valueLength) % 2 != 0 || keyLength == 0 || valueLength == 0 || keyOffset < 20 + count * 12 || valueOffset < 20 + count * 12 || keyOffset > data.Length - keyLength || valueOffset > data.Length - valueLength) {
                throw new InvalidDataException("Invalid parent locator string.");
                }
            result.Add(Encoding.Unicode.GetString(data, keyOffset, keyLength), Encoding.Unicode.GetString(data, valueOffset, valueLength));
            }
        return result;
        }

    private int BatIndex(long block) => checked((int)(block + block / _chunkRatio));
    protected override void ReadVirtual(long offset, Span<byte> destination) {
        Span<byte> bit = stackalloc byte[1];
        while (!destination.IsEmpty) {
            Check();
            long block = offset / _blockSize;
            int within = (int)(offset % _blockSize);
            int count = Math.Min(destination.Length, checked((int)_sectorSize) - within % (int)_sectorSize);
            ulong entry = _bat[BatIndex(block)];
            int state = (int)(entry & 7);
            bool present = state == 6;
            if (state == 7) {
                if (_parent is null) { throw new InvalidDataException("A partial VHDX block has no parent."); }
                int bitmapIndex = checked((int)((block / _chunkRatio + 1) * (_chunkRatio + 1) - 1));
                ulong bitmap = _bat[bitmapIndex];
                if ((bitmap & 7) != 6) { throw new InvalidDataException("A partial VHDX block has no sector bitmap."); }
                long sector = (block % _chunkRatio * _blockSize + within) / _sectorSize;
                ReadPhysical(checked((long)(bitmap & 0xfffffffffff00000)) + sector / 8, bit);
                present = (bit[0] & (1 << (int)(sector % 8))) != 0;
                }
            if (present) { ReadPhysical(checked((long)(entry & 0xfffffffffff00000)) + within, destination.Slice(0, count)); }
            else if (_parent is not null && (state == 0 || state == 7)) {
                _parent.Position = offset; _parent.ReadExactly(destination.Slice(0, count));
                }
            else { destination.Slice(0, count).Clear(); }
            offset += count; destination = destination.Slice(count);
            }
        }

    protected override void WriteVirtual(long offset, ReadOnlySpan<byte> source) {
        BeginChanges();
        while (!source.IsEmpty) {
            Check();
            long block = offset / _blockSize;
            int within = (int)(offset % _blockSize);
            int count = Math.Min(source.Length, checked((int)_blockSize) - within);
            int index = BatIndex(block);
            ulong entry = _bat[index];
            long physical;
            if ((entry & 7) == 6) { physical = checked((long)(entry & 0xfffffffffff00000)); }
            else {
                physical = Align(Image.Length, MiB);
                Image.SetLength(checked(physical + _blockSize));
                byte[] buffer = new byte[65536];
                for (long cursor = 0; cursor < _blockSize; cursor += buffer.Length) {
                    Check();
                    int size = (int)Math.Min(buffer.Length, _blockSize - cursor);
                    buffer.AsSpan(0, size).Clear();
                    int readable = (int)Math.Min(size, Math.Max(0, Capacity - block * _blockSize - cursor));
                    if (readable > 0) { ReadVirtual(block * _blockSize + cursor, buffer.AsSpan(0, readable)); }
                    if (buffer.AsSpan(0, size).IndexOfAnyExcept((byte)0) >= 0) { WritePhysical(physical + cursor, buffer.AsSpan(0, size)); }
                    }
                _bat[index] = checked((ulong)physical) | 6;
                byte[] tableEntry = new byte[8]; Put64(tableEntry, 0, _bat[index]);
                WritePhysical(_batOffset + index * 8L, tableEntry);
                }
            WritePhysical(physical + within, source.Slice(0, count));
            offset += count; source = source.Slice(count);
            }
        }

    private void BeginChanges() {
        if (_changed) { return; }
        Guid.NewGuid().TryWriteBytes(_header.AsSpan(16, 16));
        Guid.NewGuid().TryWriteBytes(_header.AsSpan(32, 16));
        ulong sequence = U64(_header, 8);
        Put64(_header, 8, checked(sequence + 1)); SetChecksum(_header); WritePhysical(65536, _header);
        Put64(_header, 8, checked(sequence + 2)); SetChecksum(_header); WritePhysical(131072, _header);
        _changed = true;
        }

    internal static void Create(Stream output, long capacity) {
        if (capacity < MiB || capacity % 512 != 0 || capacity > 64L * 1024 * 1024 * 1024 * 1024) { throw new ArgumentOutOfRangeException(nameof(capacity)); }
        const uint blockSize = 2 * 1024 * 1024;
        long blocks = (capacity + blockSize - 1) / blockSize;
        long batLength = Align((blocks + (blocks - 1) / 2048) * 8, MiB);
        long metadataOffset = 2 * MiB + batLength;
        output.SetLength(metadataOffset + MiB);
        output.Write("vhdxfile"u8); output.Write(Encoding.Unicode.GetBytes("MNX disk image provider"));
        byte[] header = new byte[4096]; "head"u8.CopyTo(header); Put64(header, 8, 1);
        Guid.NewGuid().TryWriteBytes(header.AsSpan(16, 16)); Guid.NewGuid().TryWriteBytes(header.AsSpan(32, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(66), 1); Put32(header, 68, (uint)MiB); Put64(header, 72, (ulong)MiB);
        SetChecksum(header); output.Position = 65536; output.Write(header);
        Put64(header, 8, 2); SetChecksum(header); output.Position = 131072; output.Write(header);
        byte[] regions = new byte[65536]; "regi"u8.CopyTo(regions); Put32(regions, 8, 2);
        BatGuid.TryWriteBytes(regions.AsSpan(16, 16)); Put64(regions, 32, 2 * (ulong)MiB); Put32(regions, 40, (uint)batLength); Put32(regions, 44, 1);
        MetadataGuid.TryWriteBytes(regions.AsSpan(48, 16)); Put64(regions, 64, (ulong)metadataOffset); Put32(regions, 72, (uint)MiB); Put32(regions, 76, 1);
        SetChecksum(regions); output.Position = 196608; output.Write(regions); output.Position = 262144; output.Write(regions);
        byte[] metadata = new byte[65536 + 64]; "metadata"u8.CopyTo(metadata); BinaryPrimitives.WriteUInt16LittleEndian(metadata.AsSpan(10), 5);
        WriteMetadata(metadata, 0, ParametersGuid, 65536, 8, 4); Put32(metadata, 65536, blockSize);
        WriteMetadata(metadata, 1, SizeGuid, 65544, 8, 6); Put64(metadata, 65544, (ulong)capacity);
        WriteMetadata(metadata, 2, LogicalGuid, 65552, 4, 6); Put32(metadata, 65552, 512);
        WriteMetadata(metadata, 3, PhysicalGuid, 65556, 4, 6); Put32(metadata, 65556, 4096);
        WriteMetadata(metadata, 4, Page83Guid, 65560, 16, 6); Guid.NewGuid().TryWriteBytes(metadata.AsSpan(65560, 16));
        output.Position = metadataOffset; output.Write(metadata);
        }
    private static void WriteMetadata(byte[] table, int index, Guid id, uint offset, uint length, uint flags) {
        int entry = 32 + index * 32; id.TryWriteBytes(table.AsSpan(entry, 16));
        Put32(table, entry + 16, offset); Put32(table, entry + 20, length); Put32(table, entry + 24, flags);
        }
    private static bool ValidChecksum(byte[] data, ReadOnlySpan<byte> signature) {
        if (!data.AsSpan().StartsWith(signature)) { return false; }
        uint expected = U32(data, 4); byte[] copy = (byte[])data.Clone(); SetChecksum(copy);
        return U32(copy, 4) == expected;
        }
    private static void SetChecksum(byte[] data) {
        data.AsSpan(4, 4).Clear(); uint crc = uint.MaxValue;
        foreach (byte value in data) {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) { crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0x82f63b78U : 0); }
            }
        Put32(data, 4, ~crc);
        }
    protected override void Dispose(bool disposing) {
        if (disposing) { _parent?.Dispose(); }
        base.Dispose(disposing);
        }
    }
