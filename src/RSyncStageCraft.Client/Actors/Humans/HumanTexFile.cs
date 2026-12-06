using System.Buffers.Binary;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// BC7 brief r4: the game's <c>.tex</c> header, as Lumina 8.0.1 documents it
/// (<c>Lumina.Data.Files.TexFile.TexHeader</c>), read from its 80 bytes. Only
/// the fields BC7 at save needs are kept. Memory only.
/// </summary>
/// <param name="Attributes">The type flags (<c>TexHeader.Type</c>).</param>
/// <param name="Format">The texture format code.</param>
/// <param name="MipCount">The low 7 bits of the mip byte (<c>TexHeader.MipCount</c>); the top bit is Lumina's <c>MipUnknownFlag</c>, not a count.</param>
/// <param name="ArraySize">Lumina: set to 0 unless the type is a 2D array.</param>
/// <param name="LodIndices">The three LoD entries: mip <b>indices</b>, not byte offsets (Lumina).</param>
/// <param name="SurfaceOffsets">The thirteen byte offsets of the mips from the file's start; 0 where no mip exists.</param>
public sealed record HumanTexHeader(
    uint Attributes,
    uint Format,
    int Width,
    int Height,
    int Depth,
    int MipCount,
    bool MipUnknownFlag,
    int ArraySize,
    IReadOnlyList<uint> LodIndices,
    IReadOnlyList<uint> SurfaceOffsets);

/// <summary>
/// BC7 brief r4, "TEX validation": the header parse and the structure rules
/// for an eligible source and for Penumbra's BC7 output. Format codes and
/// attribute bits are Lumina 8.0.1's (<c>TexFile.TextureFormat</c>,
/// <c>TexFile.Attribute</c>). A source that fails a rule is not eligible (kept
/// as it is); an output that fails one refuses the save.
/// </summary>
public static class HumanTexFile
{
    public const int HeaderBytes = 80;

    /// <summary>Lumina <c>TextureFormat.B8G8R8A8</c> (also named A8R8G8B8).</summary>
    public const uint FormatB8G8R8A8 = 0x1450;

    /// <summary>Lumina <c>TextureFormat.B8G8R8X8</c> (also named R8G8B8X8).</summary>
    public const uint FormatB8G8R8X8 = 0x1451;

    /// <summary>Lumina <c>TextureFormat.BC7</c>.</summary>
    public const uint FormatBc7 = 0x6432;

    /// <summary>Lumina <c>Attribute.TextureType2D</c>.</summary>
    public const uint TextureType2D = 0x800000;

    /// <summary>Lumina <c>Attribute.TextureTypeMask</c> (1D, 2D, 3D, cube and 2D array).</summary>
    public const uint TextureTypeMask = 0x13c00000;

    /// <summary>Lumina: at most 13 mips (the length of the surface offset table).</summary>
    public const int MaximumMips = 13;

    /// <summary>E1: the largest side converted.</summary>
    public const int MaximumSide = 4096;

    /// <summary>E1: the smallest side converted (one BC7 block).</summary>
    public const int MinimumSide = 4;

    private const int LodCount = 3;
    private const int SurfaceCount = 13;
    private const byte MipFlag = 0x80;

    /// <summary>The header of <paramref name="bytes"/> (at least <see cref="HeaderBytes"/>), or null when too short.</summary>
    public static HumanTexHeader? ReadHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderBytes)
            return null;
        var mips = bytes[14];
        var lods = new uint[LodCount];
        for (var i = 0; i < LodCount; i++)
            lods[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(16 + 4 * i)..]);
        var surfaces = new uint[SurfaceCount];
        for (var i = 0; i < SurfaceCount; i++)
            surfaces[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(28 + 4 * i)..]);
        return new HumanTexHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(bytes),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[10..]),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[12..]),
            mips & ~MipFlag,
            (mips & MipFlag) != 0,
            bytes[15],
            lods,
            surfaces);
    }

    /// <summary>One mip level's exact size in <paramref name="format"/>, or null for a format this check does not size.</summary>
    public static long? LevelBytes(uint format, int width, int height)
    {
        if (width < 1 || height < 1)
            return null;
        return format switch
        {
            FormatB8G8R8A8 or FormatB8G8R8X8 => 4L * width * height,
            FormatBc7 => 16L * ((width + 3) / 4) * ((height + 3) / 4),
            _ => null,
        };
    }

    /// <summary>
    /// Null when <paramref name="header"/> describes an eligible source of
    /// <paramref name="fileLength"/> bytes; otherwise why not. Only the 32-bit
    /// colour formats are sources: every block-compressed format (BC1 to BC7,
    /// BC4 and BC6H included) and every unknown one is kept as it is.
    /// </summary>
    public static string? SourceProblem(HumanTexHeader header, long fileLength)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (header.Format is not (FormatB8G8R8A8 or FormatB8G8R8X8))
            return "not an uncompressed 32-bit colour texture";
        return Structure(header, fileLength, header.Format);
    }

    /// <summary>
    /// Null when <paramref name="output"/> is a valid BC7 conversion of
    /// <paramref name="source"/>, <paramref name="fileLength"/> bytes long;
    /// otherwise why not. The mip count is the one actually written, within bounds.
    /// </summary>
    public static string? OutputProblem(HumanTexHeader source, HumanTexHeader output, long fileLength)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(output);
        if (output.Format != FormatBc7)
            return "the converted texture is not BC7";
        if (output.Width != source.Width || output.Height != source.Height)
            return "the converted texture's size differs from the original's";
        return Structure(output, fileLength, FormatBc7);
    }

    /// <summary>The structure rules shared by sources and outputs.</summary>
    private static string? Structure(HumanTexHeader header, long fileLength, uint format)
    {
        if (fileLength < HeaderBytes)
            return "the file is shorter than a texture header";
        if ((header.Attributes & TextureTypeMask) != TextureType2D)
            return "not a plain 2D texture";
        if (!IsSide(header.Width) || !IsSide(header.Height))
            return $"its sides are not powers of two from {MinimumSide} to {MaximumSide}";
        // Lumina: depth is 1 unless 3D, array size 0 unless a 2D array. 0 and 1 are both accepted for each, as writers differ.
        if (header.Depth > 1)
            return "it has depth";
        if (header.ArraySize > 1)
            return "it is a texture array";
        var largestMips = MipLimit(Math.Max(header.Width, header.Height));
        if (header.MipCount < 1 || header.MipCount > largestMips)
            return "its mip count is out of range";
        foreach (var lod in header.LodIndices)
        {
            if (lod >= header.MipCount)
                return "a level-of-detail entry names a mip that does not exist";
        }
        long expected = HeaderBytes;
        for (var level = 0; level < SurfaceCount; level++)
        {
            var offset = header.SurfaceOffsets[level];
            if (level >= header.MipCount)
            {
                if (offset != 0)
                    return "an unused mip offset is not zero";
                continue;
            }
            if (offset != expected)
                return "the mips are not laid out one after another from the header";
            var size = LevelBytes(format, Math.Max(1, header.Width >> level), Math.Max(1, header.Height >> level))!.Value;
            expected += size;
        }
        return fileLength == expected ? null : "the file's length does not match its mips";
    }

    private static bool IsSide(int side) => side is >= MinimumSide and <= MaximumSide && (side & (side - 1)) == 0;

    /// <summary>log2(<paramref name="largest"/>) + 1, capped at the table's 13 entries.</summary>
    private static int MipLimit(int largest)
    {
        var count = 1;
        while (largest > 1)
        {
            largest >>= 1;
            count++;
        }
        return Math.Min(count, MaximumMips);
    }

    /// <summary>The largest eligible source: 4096 x 4096 x 4 bytes, with every mip, plus the header.</summary>
    public static long MaximumSourceBytes { get; } = SourceBytesAtCap();

    private static long SourceBytesAtCap()
    {
        long total = HeaderBytes;
        for (var level = 0; level < MaximumMips; level++)
            total += LevelBytes(FormatB8G8R8A8, Math.Max(1, MaximumSide >> level), Math.Max(1, MaximumSide >> level))!.Value;
        return total;
    }

    /// <summary>The largest valid BC7 output: the same cap, with every mip.</summary>
    public static long MaximumOutputBytes { get; } = OutputBytesAtCap();

    private static long OutputBytesAtCap()
    {
        long total = HeaderBytes;
        for (var level = 0; level < MaximumMips; level++)
            total += LevelBytes(FormatBc7, Math.Max(1, MaximumSide >> level), Math.Max(1, MaximumSide >> level))!.Value;
        return total;
    }
}
