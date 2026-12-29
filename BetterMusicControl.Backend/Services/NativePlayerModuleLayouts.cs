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
                || codeHeader.VirtualAddress <= 0
                || codeHeader.VirtualSize <= 0
                || (long)codeHeader.VirtualAddress + codeHeader.VirtualSize > pe.SizeOfImage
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
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentOutOfRangeException)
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
    int SeekRootRva,
    NativeModuleFingerprint Version)
{
    internal const int SongPointerOffset = 0x30;
    internal const int CaptionPointerOffset = 0xF8;
    internal const int DurationOffset = 0x118;
    internal const int PositionOffset = 0x120;
    internal const int MixSongIdOffset = 0x128;

    private static readonly string[] SeekAnchorStrings =
    [
        "UploadKGPlayerDump",
        "EnableUseCostomPresenter",
        "[PlaybackControl::MultimediaCore",
    ];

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

            if (resolved is not { } found)
            {
                return null;
            }

            var seekRootRva = ResolveSeekRootRva(image, sections, cancellationToken);
            return found with { SeekRootRva = seekRootRva };
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentOutOfRangeException)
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
            ? new((int)slot, (int)playerVtable, song, 0, default)
            : null;
    }

    /// <summary>
    /// Dynamically locates the x64 kugou.dll MultimediaCore seek service
    /// singleton slot across client versions without hardcoding PE timestamps
    /// or image sizes.
    /// Tier 1 walks from MultimediaCore's unique diagnostic strings in .rdata
    /// to its .pdata RUNTIME_FUNCTION and extracts the unique thread-safe
    /// singleton getter called inside it.
    /// Tier 2 falls back to scanning singleton getters whose constructor sets
    /// the dual vtable + +0x10/+0x18 audio sub-object layout.
    /// </summary>
    private static int ResolveSeekRootRva(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        CancellationToken cancellationToken)
    {
        var byAnchor = ResolveSeekRootByMultimediaCoreAnchor(image, sections, cancellationToken);
        if (byAnchor > 0)
        {
            return byAnchor;
        }

        return ResolveSeekRootBySingletonConstructor(image, sections, cancellationToken);
    }

    private static int ResolveSeekRootByMultimediaCoreAnchor(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        CancellationToken cancellationToken)
    {
        var pdata = sections.FirstOrDefault(section => section.Name == ".pdata");
        if (pdata.PointerToRawData <= 0
            || pdata.SizeOfRawData < 12
            || pdata.PointerToRawData > image.Length - pdata.SizeOfRawData)
        {
            return 0;
        }

        var pdataLength = pdata.VirtualSize > 0
            ? Math.Min(pdata.VirtualSize, pdata.SizeOfRawData)
            : pdata.SizeOfRawData;
        if (pdataLength < 12)
        {
            return 0;
        }

        var pdataBytes = image.Slice(pdata.PointerToRawData, pdataLength);
        var resolvedSlots = new HashSet<int>();

        foreach (var anchor in SeekAnchorStrings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var needle = System.Text.Encoding.Unicode.GetBytes(anchor);
            foreach (var roSection in sections)
            {
                if (!HasAnyFlag(roSection, SectionCharacteristics.MemRead)
                    || HasAnyFlag(roSection, SectionCharacteristics.MemExecute)
                    || roSection.PointerToRawData <= 0
                    || roSection.SizeOfRawData <= needle.Length
                    || roSection.PointerToRawData > image.Length - roSection.SizeOfRawData)
                {
                    continue;
                }

                var dataSpan = image.Slice(roSection.PointerToRawData, roSection.SizeOfRawData);
                var searchOffset = 0;
                while (searchOffset < dataSpan.Length)
                {
                    var idx = dataSpan[searchOffset..].IndexOf(needle);
                    if (idx < 0)
                    {
                        break;
                    }

                    var stringRva = roSection.VirtualAddress + searchOffset + idx;
                    searchOffset += idx + 2;

                    foreach (var execSection in sections)
                    {
                        var code = GetExecutableSection(image, execSection);
                        if (code.Length < 16)
                        {
                            continue;
                        }

                        for (var i = 2; i <= code.Length - 4; i++)
                        {
                            // RIP-relative ModRM byte (mod=00, rm=101 -> (b & 0xC7) == 0x05)
                            // preceded by REX.W + LEA/MOV (48/4C 8D/8B).
                            if ((code[i - 1] & 0xC7) != 0x05
                                || (code[i - 2] is not (0x8D or 0x8B)))
                            {
                                continue;
                            }

                            var disp = BinaryPrimitives.ReadInt32LittleEndian(code.Slice(i, 4));
                            if ((long)execSection.VirtualAddress + i + 4 + disp != stringRva)
                            {
                                continue;
                            }

                            var refRva = execSection.VirtualAddress + i - 2;
                            if (!TryFindRuntimeFunction(pdataBytes, refRva, out var fnBegin, out var fnEnd))
                            {
                                continue;
                            }

                            var fnLength = fnEnd - fnBegin;
                            if (fnLength is < 32 or > 0x10000)
                            {
                                continue;
                            }

                            var fnCode = GetCode(image, sections, fnBegin, fnLength);
                            if (fnCode.Length != fnLength)
                            {
                                continue;
                            }

                            var fnSlots = new HashSet<int>();
                            for (var callOff = 0; callOff <= fnCode.Length - 5; callOff++)
                            {
                                if (fnCode[callOff] != 0xE8)
                                {
                                    continue;
                                }

                                var callDisp = BinaryPrimitives.ReadInt32LittleEndian(fnCode.Slice(callOff + 1, 4));
                                var calleeRva = (long)fnBegin + callOff + 5 + callDisp;
                                if (TryExtractThreadSafeSingleton(image, sections, calleeRva, out var slotRva, out _))
                                {
                                    fnSlots.Add(slotRva);
                                }
                            }

                            if (fnSlots.Count == 1)
                            {
                                resolvedSlots.Add(fnSlots.First());
                            }
                        }
                    }
                }
            }
        }

        return resolvedSlots.Count == 1 ? resolvedSlots.First() : 0;
    }

    private static int ResolveSeekRootBySingletonConstructor(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> movRaxRip = [0x48, 0x8B, 0x05];
        var resolved = 0;
        foreach (var section in sections)
        {
            var code = GetExecutableSection(image, section);
            var scanned = 0;
            while (code.Length - scanned >= 0x50)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var match = code[scanned..].IndexOf(movRaxRip);
                if (match < 0)
                {
                    break;
                }

                var offset = scanned + match;
                scanned = offset + 1;

                var candidateRva = (long)section.VirtualAddress + offset;
                if (!TryExtractThreadSafeSingleton(image, sections, candidateRva, out var slotRva, out var ctorRva)
                    || ctorRva <= 0)
                {
                    continue;
                }

                if (!MatchesSeekServiceConstructor(image, sections, ctorRva))
                {
                    continue;
                }

                if (resolved != 0 && resolved != slotRva)
                {
                    return 0;
                }

                resolved = slotRva;
            }
        }

        return resolved;
    }

    private static bool TryExtractThreadSafeSingleton(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        long fnRva,
        out int slotRva,
        out long ctorRva)
    {
        slotRva = 0;
        ctorRva = 0;
        var fn = GetCode(image, sections, fnRva, 0x90);
        if (fn.Length < 0x48)
        {
            return false;
        }

        var maxStart = Math.Min(24, fn.Length - 0x40);
        for (var p = 0; p <= maxStart; p++)
        {
            if (fn[p] != 0x48 || fn[p + 1] != 0x8B || fn[p + 2] != 0x05)
            {
                continue;
            }

            var s1 = ReadRipTarget(fn, fnRva, p + 3);
            if (!sections.Any(section => HasAnyFlag(section, SectionCharacteristics.MemWrite)
                                         && ContainsVirtualRange(section, s1, sizeof(long))))
            {
                continue;
            }

            var casEnd = -1;
            var casLimit = Math.Min(fn.Length - 9, p + 34);
            for (var q = p + 7; q <= casLimit; q++)
            {
                if (fn[q] == 0xF0
                    && fn[q + 1] == 0x48
                    && fn[q + 2] == 0x0F
                    && fn[q + 3] == 0xB1
                    && (fn[q + 4] & 0xC7) == 0x05
                    && ReadRipTarget(fn, fnRva, q + 5) == s1)
                {
                    casEnd = q + 9;
                    break;
                }
            }

            if (casEnd < 0)
            {
                continue;
            }

            var storeLimit = Math.Min(fn.Length - 7, casEnd + 76);
            for (var r = casEnd; r <= storeLimit; r++)
            {
                if (fn[r] == 0x48
                    && fn[r + 1] == 0x89
                    && (fn[r + 2] & 0xC7) == 0x05
                    && ReadRipTarget(fn, fnRva, r + 3) == s1)
                {
                    // Last relative call before the singleton pointer store is the constructor.
                    for (var k = r - 5; k >= casEnd; k--)
                    {
                        if (fn[k] == 0xE8)
                        {
                            ctorRva = ReadRipTarget(fn, fnRva, k + 1);
                            break;
                        }
                    }

                    slotRva = (int)s1;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesSeekServiceConstructor(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        long ctorRva)
    {
        var ctor = GetCode(image, sections, ctorRva, 0xD8);
        if (ctor.Length < 0xB8)
        {
            return false;
        }

        // Verify dual vtable writes [rcx] / [rcx+0x08] from .rdata and sub-object
        // allocations of 0x38 (stored at [rbx+0x10]) and 0x20 (stored at [rbx+0x18]).
        var vtableWrites = 0;
        var hasAlloc38 = false;
        var hasAlloc20 = false;
        var hasStore10 = false;
        var hasStore18 = false;
        for (var i = 0; i <= ctor.Length - 10; i++)
        {
            if (ctor[i] == 0x48 && ctor[i + 1] == 0x8D && (ctor[i + 2] & 0xC7) == 0x05)
            {
                var target = ReadRipTarget(ctor, ctorRva, i + 3);
                if (IsVtable(sections, target))
                {
                    vtableWrites++;
                }
            }

            if (ctor[i] == 0xB9 && ctor[i + 2] == 0x00 && ctor[i + 3] == 0x00 && ctor[i + 4] == 0x00)
            {
                if (ctor[i + 1] == 0x38) hasAlloc38 = true;
                if (ctor[i + 1] == 0x20) hasAlloc20 = true;
            }

            if (ctor[i] == 0x48 && ctor[i + 1] == 0x89 && (ctor[i + 2] & 0xC0) == 0x40)
            {
                if (ctor[i + 3] == 0x10) hasStore10 = true;
                if (ctor[i + 3] == 0x18) hasStore18 = true;
            }
        }

        return vtableWrites >= 6 && hasAlloc38 && hasAlloc20 && hasStore10 && hasStore18;
    }

    private static bool TryFindRuntimeFunction(
        ReadOnlySpan<byte> pdataBytes,
        int rva,
        out int beginAddress,
        out int endAddress)
    {
        if (rva < 0)
        {
            beginAddress = 0;
            endAddress = 0;
            return false;
        }

        var target = (uint)rva;
        var count = pdataBytes.Length / 12;
        var low = 0;
        var high = count - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            var off = mid * 12;
            var begin = BinaryPrimitives.ReadUInt32LittleEndian(pdataBytes.Slice(off, 4));
            var end = BinaryPrimitives.ReadUInt32LittleEndian(pdataBytes.Slice(off + 4, 4));
            // Trailing zero-padded entries after the real .pdata table always lie to the right.
            if (begin == 0 && end == 0)
            {
                high = mid - 1;
            }
            else if (target < begin)
            {
                high = mid - 1;
            }
            else if (target >= end)
            {
                low = mid + 1;
            }
            else
            {
                beginAddress = (int)begin;
                endAddress = (int)end;
                return true;
            }
        }

        beginAddress = 0;
        endAddress = 0;
        return false;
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
