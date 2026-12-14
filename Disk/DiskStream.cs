using System.Buffers.Binary;

namespace MnxDisk;

/// <summary>A bounded virtual disk cursor over a container owned by this stream.</summary>
internal abstract class DiskStream : Stream {
    protected readonly FileStream Image;
    protected readonly Action Check;
    private long _position;
    protected long Capacity;
    internal Guid DiskId { get; set; }
    private readonly bool _ownsImage;
    protected DiskStream(string path, bool writable, Action check, FileStream? image = null) {
        _ownsImage = image is null;
        if (_ownsImage) { DiskPlugin.ArchivePaths.CheckFile(path); }
        Image = image ?? new FileStream(path, FileMode.Open, writable ? FileAccess.ReadWrite : FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        Check = check;
        }
    public override bool CanRead => Image.CanRead;
    public override bool CanSeek => Image.CanSeek;
    public override bool CanWrite => Image.CanWrite;
    public override long Length => Capacity;
    public override long Position {
        get => _position;
        set {
            if (value < 0) { throw new ArgumentOutOfRangeException(nameof(value)); }
            _position = value;
            }
        }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) {
        Check();
        if (_position >= Capacity) { return 0; }
        int wanted = (int)Math.Min(buffer.Length, Capacity - _position);
        ReadVirtual(_position, buffer.Slice(0, wanted));
        _position += wanted;
        return wanted;
        }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) {
        Check();
        if (!CanWrite) { throw new NotSupportedException("This disk was opened read-only."); }
        if (_position > Capacity - buffer.Length) { throw new IOException("A disk write exceeds its virtual capacity."); }
        WriteVirtual(_position, buffer);
        _position += buffer.Length;
        }
    protected abstract void ReadVirtual(long offset, Span<byte> destination);
    protected abstract void WriteVirtual(long offset, ReadOnlySpan<byte> source);
    public override long Seek(long offset, SeekOrigin origin) {
        Position = origin switch {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
        return Position;
        }
    public override void SetLength(long value) => throw new NotSupportedException("Resizing virtual disks is not an archive operation.");
    public override void Flush() { Image.Flush(); }
    protected override void Dispose(bool disposing) {
        if (disposing && _ownsImage) { Image.Dispose(); }
        base.Dispose(disposing);
        }
    protected byte[] ReadPhysical(long offset, int length) {
        byte[] data = new byte[length];
        ReadPhysical(offset, data);
        return data;
        }
    protected void ReadPhysical(long offset, Span<byte> destination) {
        if (offset < 0 || offset > Image.Length - destination.Length) {
            throw new InvalidDataException("A disk allocation points outside the container.");
            }
        Check();
        Image.Position = offset;
        Image.ReadExactly(destination);
        }
    protected void WritePhysical(long offset, ReadOnlySpan<byte> source) {
        if (offset < 0) { throw new InvalidDataException("Negative container offset."); }
        Check();
        Image.Position = offset;
        Image.Write(source);
        }
    protected static long Align(long value, long alignment) => checked((value + alignment - 1) / alignment * alignment);
    protected static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
    protected static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
    protected static uint B32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
    protected static ulong B64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset, 8));
    protected static void Put32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(offset, 4), value);
    protected static void Put64(Span<byte> data, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(offset, 8), value);
    protected static void Big32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(data.Slice(offset, 4), value);
    protected static void Big64(Span<byte> data, int offset, ulong value) => BinaryPrimitives.WriteUInt64BigEndian(data.Slice(offset, 8), value);
    protected static bool PowerOfTwo(uint value) => value != 0 && (value & (value - 1)) == 0;
    }
