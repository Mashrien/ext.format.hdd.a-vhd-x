# VHD / VHDX FAT filesystem provider

`ext.format.hdd.a-vhd-x` is an independent native MNX archive provider. Plugin
release **1.1.0.build** supports hosts **3.1.0–3.1.999.65535**, archive ABI 1.
The build counter is reserved by `PluginBuild.targets` and the descriptor reads
the same four-part version from the built assembly.

The provider opens VHD/VHDX virtual disks and exposes actual FAT12/16/32 files
and directories. It implements open/browse, bounded in-memory read, seekable
entry streams, extract, create, add, replace, and recursive remove. It uses
internal C# container/FAT implementations plus the BCL. It does not mount disks,
launch external programs, or substitute opaque partition blobs for filesystems.

## Supported containers

- VHD fixed and dynamically expanding disks, plus differencing VHD/AVHD with
  a resolvable relative local parent. Footer/header checksums, geometry, BAT
  ranges, bitmap/data extents, and overlapping allocations are checked.
- VHDX fixed/dynamic disks and differencing VHDX/AVHDX with relative local
  parents. CRC32C header/region tables, required metadata, BAT states, and
  sector bitmaps are interpreted. Reads resolve partial sectors through their
  parent. Editing promotes a partial block into a fully populated child block.
- Parent identity and capacity must agree; VHDX logical sector size must also
  agree. Parent chains are limited to 16 files and cycle checked. Parents are
  opened read-only and never included in the stage commit. Parent images must
  remain unchanged while their child is in use. Rooted/network parent locators,
  missing parents, links/devices, and mismatched parents are rejected. VHD can
  fall back to the header's parent filename beside the child.

VHD capacity is bounded to 2 TiB and its BAT to 4,194,304 entries; block sizes
are powers of two from 512 bytes through 256 MiB. VHDX capacity is at most
64 TiB, block sizes 1–256 MiB, and logical/physical sectors 512 or 4096 bytes.
Its BAT is bounded to 8,388,608 entries and parsed metadata payload to 16 MiB.
FAT limits can be smaller than these container limits.

VHDX files requiring log recovery are rejected. Log replay, virtual resizing,
compaction, encryption, and unknown required regions/metadata are not
implemented. Optional regions and existing container metadata remain present
in the full staging copy. FAT partition discovery currently assumes 512-byte
partition-table logical sectors; unpartitioned FAT BPBs support their standard
512/1024/2048/4096-byte sector sizes. Other filesystem types are not exposed.

## Filesystem editing and creation

The [vendored FAT core](Fat/README.md) reads standard FAT12/16/32 and VFAT
long names. Unpartitioned volumes list files directly; supported FAT volumes
inside MBR/extended/GPT disks appear under `partitionN`. Non-FAT partitions
are preserved but unexposed. A disk with no supported FAT filesystem is
rejected. NTFS, exFAT, FATX, and filesystem repair are outside this plugin.

Edits copy the physical child container to a private staging file beside the
original, then update existing FAT allocations/directory records and validate
the resulting catalogue before atomic replacement. Existing disk geometry,
partitions, boot regions, unaffected file contents and metadata remain intact.
The original survives cancellation, read/source errors, and out-of-space
failures. A stage requires physical-container space plus any newly allocated
blocks. A child edit does not rewrite or flatten its parent.

Creation makes a **128 MiB FAT16** data disk: dynamic VHD for `.vhd`/`.avhd`,
and dynamic VHDX for `.vhdx`/`.avhdx`. New `.avhd`/`.avhdx` files are standalone
because archive ABI 1 has no parent/capacity selector. Existing differencing
images retain their relationship on edits. No bootloader is installed.

FAT bounds are 4,194,304 clusters, 32 MiB FAT table, 16 MiB per directory,
250,000 entries, 128 directory levels, 4,096 path characters, 255 characters
per component, and 32-bit file sizes. Mirror disagreement, cross-links, cycles,
invalid geometry and unsafe/colliding names are rejected. New names receive
VFAT records and unique ASCII 8.3 aliases; legacy short names use CP437. FAT
FSInfo free-space hints become unknown after edits. See the core README for
its API and exact timestamp/partition behavior.

## Build and verification

```sh
./build.sh
python3 tests/smoke.py
```

Linux output:
`../MNX_Builds/ext.format.hdd.a-vhd-x/linux-x64/ext.format.hdd.a-vhd-x.mnxp`.
An optional first build-script argument overrides the output directory. Only
the `.mnxp` is distributed. Normal system runtime libraries are required;
there is no separately deployed .NET runtime or container/filesystem library.

Windows builds use `./build.ps1` in a Windows .NET 10 NativeAOT environment.
The target uses the sibling providers' explicit x86-64-v3/AVX2 baseline and
`.mnxp` extension. Windows compilation/runtime have not been verified.

The single consolidated native smoke passed create/open/add/replace/read,
range reads, extraction, recursive deletion and original preservation after
failed edits. Both authored dynamic formats were converted with qemu-img;
mtools extracted exact edited payloads from those converted disks. Tests use
only temporary regular files. Fixed and differencing foreign-image variants
were reviewed in code but were not exhaustively exercised. The final rebuild
adds stricter relative-parent validation and per-container version reporting.

`NativeExports.cs`, `PluginProtocol.cs`, and `include/mnx_plugin.h` retain the
existing MNX request/read/entry-stream contract. Operational requests check
host/plugin release ranges in both directions. Cancellation checks run during
I/O/allocation loops; native callback pointers are retained only for their
current call. A stream handle owns its session until closed.

Format references: [QEMU VHDX structures](https://github.com/qemu/qemu/blob/master/block/vhdx.h)
and [QEMU VHD implementation](https://github.com/qemu/qemu/blob/master/block/vpc.c).
License: GPL-3.0-only, matching reused MNX archive/staging infrastructure.
