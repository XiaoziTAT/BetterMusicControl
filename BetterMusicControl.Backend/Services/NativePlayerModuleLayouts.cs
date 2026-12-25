using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection.PortableExecutable;

namespace BetterMusicControl.Services;

/// <summary>
/// PE timestamp/image-size pair identifying the exact build whose in-memory
/// field layout was resolved from the shipped module.
/// </summary>
internal readonly record struct NativeModuleFingerprint(int TimeStamp, int ImageSize)
{
    public override string ToString() => $"0x{TimeStamp:X8}/0x{ImageSize:X}";
}

/// <summary>
/// Read-only field layout for QQ Music's x86 QQMusic.dll. The three globals
/// hold the full web song id, the restored-on-next-launch id and the low
/// 32-bit id used to reject stale/torn reads respectively.
///
/// The instruction patterns and reference validation are adapted from
/// TaskbarLyrics (MIT, Copyright (c) 2026 anync).
/// </summary>
internal readonly record struct QqMusicModuleLayout(
    int PlayingIdRva,
    int RestoredIdRva,
    int LowIdRva,
    NativeModuleFingerprint Version)
{
    private const int NoReference = 0;
    private const int AmbiguousReference = -1;

    private static ReadOnlySpan<short> Getter =>
    [
        0x59, 0x8B, 0xE5, 0x5D, 0xC3, 0xB8, -1, -1, -1, -1, 0x8B, 0x4D, 0xF4, 0x64,
        0x89, 0x0D, 0x00, 0x00, 0x00, 0x00, 0x59, 0x8B, 0xE5, 0x5D, 0xC3, 0x68, -1, -1,
        -1, -1
    ];

    private static ReadOnlySpan<short> Initializer =>
    [
        0x83, 0x3D, -1, -1, -1, -1, 0xFF, 0x75, -1, 0xB9, -1, -1, -1, -1,
        0xC7, 0x45, 0xFC, 0x00, 0x00, 0x00, 0x00, 0xE8, -1, -1, -1, -1, 0x68, -1,
        -1, -1, -1, 0xE8
    ];

    private static ReadOnlySpan<short> LowId2192 =>
    [
        0x8D, 0x4D, 0xD4, 0x0F, 0x57, 0xC0, 0xA3, -1, -1, -1, -1, 0x66, 0x0F, 0x13, 0x05,
        -1, -1, -1, -1, 0x0F, 0x28, 0x05, -1, -1, -1, -1, 0x0F, 0x29, 0x05,
        -1, -1, -1, -1, 0x0F, 0x57
    ];

    private static ReadOnlySpan<short> LowId2290 =>
    [
        0x0F, 0x57, 0xC0, 0x89, 0x45, 0xE4, 0x66, 0x0F, 0x13, 0x05, -1, -1, -1, -1,
        0x0F, 0x28, 0x05, -1, -1, -1, -1, 0x0F, 0x11, 0x05, -1, -1, -1, -1,
        0xC7, 0x45, 0xE8, 0x0F, 0x00, 0x00, 0x00
    ];

    private static ReadOnlySpan<short> RestoreCopy =>
    [
        0x85, 0xFF, 0x74, -1, 0x81, 0xFE, -1, -1, -1, -1, 0x74, -1, 0x56, 0xB9,
        -1, -1, -1, -1, 0xE8, -1, -1, -1, -1, 0xBE, 0x01, 0x00, 0x00, 0x00,
        0xEB, -1, 0x8B, 0x45, 0xF0
    ];

    private static ReadOnlySpan<short> RestoreUse =>
    [
        0x0F, 0x85, -1, -1, -1, -1, 0xB9, -1, -1, -1, -1, 0xC6, 0x45, 0xFC,
        0x01, 0xE8, -1, -1, -1, -1, 0x68, -1, -1, -1, -1, 0xE8, -1, -1,
        -1, -1, 0x68
    ];

    internal static QqMusicModuleLayout? Resolve(byte[] image, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new PEReader(new MemoryStream(image, writable: false));
            var headers = reader.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.I386 || headers.PEHeader is not { Magic: PEMagic.PE32 } pe)
            {
                return null;
            }

            var version = new NativeModuleFingerprint(headers.CoffHeader.TimeDateStamp, pe.SizeOfImage);
            var codeHeader = headers.SectionHeaders.FirstOrDefault(section => section.Name == ".text");
            var data = headers.SectionHeaders.FirstOrDefault(section => section.Name == ".data");
            if ((codeHeader.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0
                || (data.SectionCharacteristics & SectionCharacteristics.MemWrite) == 0
                || data.VirtualAddress <= 0
                || data.VirtualSize <= 0
                || (long)data.VirtualAddress + data.VirtualSize > pe.SizeOfImage)
            {
                return null;
            }

            var code = reader.GetSectionData(codeHeader.VirtualAddress).GetContent().AsSpan();
            var playing = FindReference(
                code, pe.ImageBase, data, Getter, 6, sizeof(long), [(26, -4)], cancellationToken);
            var initialized = FindReference(
                code, pe.ImageBase, data, Initializer, 10, sizeof(long), [(2, -4)], cancellationToken);
            var restored = FindReference(
                code, pe.ImageBase, data, RestoreCopy, 6, sizeof(long), [(14, 0)], cancellationToken);
            var used = FindReference(
                code, pe.ImageBase, data, RestoreUse, 7, sizeof(long), [], cancellationToken);
            var low = FindLowId(code, pe.ImageBase, data, cancellationToken);
            return playing > 0
                   && playing == initialized
                   && restored > 0
                   && restored == used
                   && restored != playing
                   && low > 0
                ? new QqMusicModuleLayout(playing, restored, low, version)
                : null;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    internal bool MatchesLoadedHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 0x40 || !header[..2].SequenceEqual("MZ"u8))
        {
            return false;
        }

        var pe = BinaryPrimitives.ReadInt32LittleEndian(header[0x3c..]);
        return pe >= 0x40
               && pe <= header.Length - 0x54
               && header.Slice(pe, 4).SequenceEqual("PE\0\0"u8)
               && BinaryPrimitives.ReadUInt16LittleEndian(header[(pe + 4)..]) == (ushort)Machine.I386
               && BinaryPrimitives.ReadInt32LittleEndian(header[(pe + 8)..]) == Version.TimeStamp
               && BinaryPrimitives.ReadUInt16LittleEndian(header[(pe + 24)..]) == (ushort)PEMagic.PE32
               && BinaryPrimitives.ReadInt32LittleEndian(header[(pe + 0x50)..]) == Version.ImageSize;
    }

    private static int FindLowId(
        ReadOnlySpan<byte> code,
        ulong imageBase,
        SectionHeader data,
        CancellationToken cancellationToken)
    {
        var first = FindReference(
            code, imageBase, data, LowId2192, 15, sizeof(uint), [(7, 8), (29, 16)], cancellationToken);
        var second = FindReference(
            code, imageBase, data, LowId2290, 10, sizeof(uint), [(24, 8)], cancellationToken);
        if (first == AmbiguousReference
            || second == AmbiguousReference
            || (first > 0 && second > 0 && first != second))
        {
            return AmbiguousReference;
        }

        return Math.Max(first, second);
    }

    private static int FindReference(
        ReadOnlySpan<byte> code,
        ulong imageBase,
        SectionHeader data,
        ReadOnlySpan<short> pattern,
        int operand,
        int fieldSize,
        ReadOnlySpan<(int Offset, int Delta)> relatedOperands,
        CancellationToken cancellationToken)
    {
        var prefixLength = pattern.IndexOf((short)-1);
        if (prefixLength <= 0)
        {
            return NoReference;
        }

        Span<byte> prefix = stackalloc byte[prefixLength];
        for (var i = 0; i < prefix.Length; i++)
        {
            prefix[i] = (byte)pattern[i];
        }

        var resolved = NoReference;
        var scan = code;
        while (scan.Length >= pattern.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = scan.IndexOf(prefix);
            if (offset < 0 || offset > scan.Length - pattern.Length)
            {
                break;
            }

            var candidate = scan.Slice(offset, pattern.Length);
            scan = scan[(offset + 1)..];
            if (!Matches(candidate, pattern))
            {
                continue;
            }

            var address = BinaryPrimitives.ReadUInt32LittleEndian(candidate[operand..]);
            var rva = address - (long)imageBase;
            if (rva < data.VirtualAddress
                || rva + fieldSize > (long)data.VirtualAddress + data.VirtualSize
                || !HasRelatedAddresses(candidate, address, relatedOperands))
            {
                continue;
            }

            if (resolved != NoReference)
            {
                return AmbiguousReference;
            }

            resolved = (int)rva;
        }

        return resolved;
    }

    private static bool HasRelatedAddresses(
        ReadOnlySpan<byte> code,
        uint address,
        ReadOnlySpan<(int Offset, int Delta)> operands)
    {
        foreach (var (offset, delta) in operands)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(code[offset..]) != (long)address + delta)
            {
                return false;
            }
        }

        return true;
    }

    private static bool Matches(ReadOnlySpan<byte> code, ReadOnlySpan<short> pattern)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] >= 0 && code[i] != pattern[i])
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Read-only layout for KuGou's x64 kugou.dll player singleton and song object.
/// The two vtables and singleton load/CAS/store pattern are adapted from
/// TaskbarLyrics (MIT, Copyright (c) 2026 anync) and AF Media Bar (MIT).
/// </summary>
internal readonly record struct KugouPlayerModuleLayout(
    int RootRva,
    int PlayerVtableRva,
    int SongVtableRva,
    NativeModuleFingerprint Version)
{
    internal const int SongPointerOffset = 0x30;
    internal const int CaptionPointerOffset = 0xF8;
    internal const int DurationOffset = 0x118;
    internal const int PositionOffset = 0x120;
    internal const int MixSongIdOffset = 0x128;

    private static ReadOnlySpan<short> Singleton =>
    [
        0x48, 0x8B, 0x05, -1, -1, -1, -1, 0xBB, 0x01, 0x00, 0x00, 0x00, 0x48, 0x3B,
        0xC3, 0x77, -1, 0x33, 0xC0, 0xF0, 0x48, 0x0F, 0xB1, 0x1D, -1, -1, -1, -1,
        0x75, -1, 0x8D, 0x4B, 0x47, 0xE8, -1, -1, -1, -1, 0x48, 0x89, 0x44, 0x24,
        0x30, 0x48, 0x85, 0xC0, 0x74, 0x0D, 0x48, 0x8B, 0xC8, 0xE8, -1, -1, -1, -1,
        0x48, 0x8B, 0xD8, 0xEB, 0x02, 0x33, 0xDB, 0xE8, -1, -1, -1, -1, 0x48, 0x8B,
        0xD3, 0x48, 0x8B, 0xC8, 0xE8, -1, -1, -1, -1, 0x48, 0x89, 0x1D, -1, -1,
        -1, -1
    ];

    private static ReadOnlySpan<short> RootConstructor =>
    [
        0x48, 0x89, 0x5C, 0x24, 0x18, 0x48, 0x89, 0x4C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC,
        0x20, 0x48, 0x8B, 0xF9, 0x48, 0x8D, 0x15, -1, -1, -1, -1, 0xE8, -1, -1,
        -1, -1, 0x90, 0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x07, 0x48,
        0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x47, 0x20, 0x33, 0xDB, 0x88, 0x5F,
        0x28, 0xB9, 0x60, 0x03, 0x00, 0x00, 0xE8, -1, -1, -1, -1, 0x48, 0x89, 0x44,
        0x24, 0x38, 0x48, 0x85, 0xC0, 0x74, 0x0A, 0x48, 0x8B, 0xC8, 0xE8, -1, -1, -1,
        -1, 0xEB, 0x03, 0x48, 0x8B, 0xC3, 0x48, 0x89, 0x47, 0x30
    ];

    private static ReadOnlySpan<short> SongVtableSetup =>
    [
        0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x06,
        0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x46, 0x08
    ];

    internal static KugouPlayerModuleLayout? Resolve(byte[] image, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new PEReader(new MemoryStream(image, writable: false));
            var headers = reader.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.Amd64 || headers.PEHeader is not { Magic: PEMagic.PE32Plus } pe)
            {
                return null;
            }

            var version = new NativeModuleFingerprint(headers.CoffHeader.TimeDateStamp, pe.SizeOfImage);
            var sections = headers.SectionHeaders;
            ReadOnlySpan<byte> start = [0x48, 0x8B, 0x05];
            KugouPlayerModuleLayout? resolved = null;
            foreach (var section in sections)
            {
                var code = GetExecutableSection(image, section);
                var scanned = 0;
                while (code.Length - scanned >= Singleton.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var match = code[scanned..].IndexOf(start);
                    if (match < 0)
                    {
                        break;
                    }

                    var offset = scanned + match;
                    scanned = offset + 1;
                    if (!Matches(code[offset..], Singleton))
                    {
                        continue;
                    }

                    var layout = ResolveCandidate(image, sections, code[offset..], section.VirtualAddress + offset);
                    if (layout is null)
                    {
                        continue;
                    }

                    var candidate = layout.Value with { Version = version };
                    if (resolved is { } existing && existing != candidate)
                    {
                        return null;
                    }

                    resolved = candidate;
                }
            }

            return resolved;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    internal bool MatchesLoadedHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 0x40 || !header[..2].SequenceEqual("MZ"u8))
        {
            return false;
        }

        var pe = BinaryPrimitives.ReadInt32LittleEndian(header[0x3c..]);
        return pe >= 0x40
               && pe <= header.Length - 0x54
               && header.Slice(pe, 4).SequenceEqual("PE\0\0"u8)
               && BinaryPrimitives.ReadUInt16LittleEndian(header[(pe + 4)..]) == (ushort)Machine.Amd64
               && BinaryPrimitives.ReadInt32LittleEndian(header[(pe + 8)..]) == Version.TimeStamp
               && BinaryPrimitives.ReadUInt16LittleEndian(header[(pe + 24)..]) == (ushort)PEMagic.PE32Plus
               && BinaryPrimitives.ReadInt32LittleEndian(header[(pe + 0x50)..]) == Version.ImageSize;
    }

    private static KugouPlayerModuleLayout? ResolveCandidate(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        ReadOnlySpan<byte> singleton,
        int singletonRva)
    {
        var slot = ReadRipTarget(singleton, singletonRva, 3);
        if (slot != ReadRipTarget(singleton, singletonRva, 24)
            || slot != ReadRipTarget(singleton, singletonRva, 82)
            || !sections.Any(section => HasAnyFlag(section, SectionCharacteristics.MemWrite)
                                        && ContainsVirtualRange(section, slot, sizeof(long))))
        {
            return null;
        }

        var rootRva = ReadRipTarget(singleton, singletonRva, 52);
        var root = GetCode(image, sections, rootRva, RootConstructor.Length);
        if (!Matches(root, RootConstructor))
        {
            return null;
        }

        var songRva = ReadRipTarget(root, rootRva, 81);
        var playerVtable = ReadRipTarget(root, rootRva, 34);
        if (!IsVtable(sections, playerVtable))
        {
            return null;
        }

        var songVtable = FindSongVtable(image, sections, songRva);
        return songVtable is { } song && playerVtable != song
            ? new((int)slot, (int)playerVtable, song, default)
            : null;
    }

    private static int? FindSongVtable(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        long constructorRva)
    {
        const int constructorPrefixBytes = 80;
        var code = GetCode(image, sections, constructorRva, constructorPrefixBytes);
        int? resolved = null;
        for (var offset = 0; offset + SongVtableSetup.Length <= code.Length; offset++)
        {
            if (!Matches(code[offset..], SongVtableSetup))
            {
                continue;
            }

            var primary = ReadRipTarget(code, constructorRva, offset + 3);
            var secondary = ReadRipTarget(code, constructorRva, offset + 13);
            if (primary == secondary || !IsVtable(sections, primary) || !IsVtable(sections, secondary))
            {
                continue;
            }

            if (resolved is { } previous && previous != primary)
            {
                return null;
            }

            resolved = (int)primary;
        }

        return resolved;
    }

    private static ReadOnlySpan<byte> GetCode(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        long rva,
        int length)
    {
        foreach (var section in sections)
        {
            var relative = rva - section.VirtualAddress;
            if (!HasAnyFlag(section, SectionCharacteristics.MemExecute)
                || relative < 0
                || relative + length > section.SizeOfRawData)
            {
                continue;
            }

            var offset = section.PointerToRawData + relative;
            if (offset >= 0 && offset + length <= image.Length)
            {
                return image.Slice((int)offset, length);
            }
        }

        return [];
    }

    private static ReadOnlySpan<byte> GetExecutableSection(ReadOnlySpan<byte> image, SectionHeader section) =>
        HasAnyFlag(section, SectionCharacteristics.MemExecute)
        && section.PointerToRawData >= 0
        && section.SizeOfRawData > 0
        && section.PointerToRawData <= image.Length - section.SizeOfRawData
            ? image.Slice(section.PointerToRawData, section.SizeOfRawData)
            : [];

    private static bool IsVtable(ImmutableArray<SectionHeader> sections, long rva) =>
        sections.Any(section => HasAnyFlag(section, SectionCharacteristics.MemRead)
                                && !HasAnyFlag(
                                    section,
                                    SectionCharacteristics.MemWrite | SectionCharacteristics.MemExecute)
                                && ContainsVirtualRange(section, rva, sizeof(long)));

    private static bool HasAnyFlag(SectionHeader section, SectionCharacteristics flags) =>
        (section.SectionCharacteristics & flags) != 0;

    private static bool ContainsVirtualRange(SectionHeader section, long rva, int length) =>
        rva >= section.VirtualAddress && rva + length <= (long)section.VirtualAddress + section.VirtualSize;

    private static long ReadRipTarget(ReadOnlySpan<byte> code, long codeRva, int offset) =>
        codeRva + offset + sizeof(int) + BinaryPrimitives.ReadInt32LittleEndian(code[offset..]);

    private static bool Matches(ReadOnlySpan<byte> code, ReadOnlySpan<short> pattern)
    {
        if (code.Length < pattern.Length)
        {
            return false;
        }

        for (var index = 0; index < pattern.Length; index++)
        {
            if (pattern[index] >= 0 && code[index] != pattern[index])
            {
                return false;
            }
        }

        return true;
    }
}
