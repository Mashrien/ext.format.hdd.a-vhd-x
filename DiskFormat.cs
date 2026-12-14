using MnxDisk;
using MnxDisk.Fat;

namespace DiskPlugin;

internal static class DiskFormat {
    internal static readonly PluginFormat Description = new PluginFormat(
        "hdd.a-vhd-x", "VHD / VHDX FAT filesystems", MnxPluginRelease.Version, "3.1.0", "3.1.999.65535",
        [".vhd", ".avhd", ".vhdx", ".avhdx"],
        [new PluginFormatVersion("1.0", "636F6E6563746978", NativeExports.AllActions),
         new PluginFormatVersion("2.0", "7668647866696C65", NativeExports.AllActions),
         new PluginFormatVersion("1.1", "55AA", NativeExports.AllActions, MagicFlags.ExplicitRange, 510, 2)], "2.0");
    internal static string VersionFor(Stream disk) => disk is VhdxDisk ? "2.0" : "1.0";
    internal static Stream Open(Stream container, bool writable, Action check) {
        if (container is not FileStream file) { throw new NotSupportedException("VHD containers require a regular file for relative parent resolution."); }
        check();
        Span<byte> magic = stackalloc byte[8];
        file.Position = 0; file.ReadExactly(magic); file.Position = 0;
        return magic.SequenceEqual("vhdxfile"u8) ? new VhdxDisk(file.Name, writable, check, image: file) : new VhdDisk(file.Name, writable, check, image: file);
        }
    internal static void Create(Stream container, string path, Action check) {
        const long capacity = 128L * 1024 * 1024;
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".vhd" or ".avhd") { VhdDisk.Create(container, capacity); }
        else if (extension is ".vhdx" or ".avhdx") { VhdxDisk.Create(container, capacity); }
        else { throw new NotSupportedException("Create requires .vhd, .avhd, .vhdx, or .avhdx."); }
        using Stream disk = Open(container, true, check);
        FatVolume.Format(disk, 0, disk.Length, check, "MNX DISK", 16);
        }
    }
