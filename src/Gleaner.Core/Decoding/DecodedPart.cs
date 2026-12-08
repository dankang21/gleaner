namespace Gleaner.Core.Decoding;

public enum BodyEncoding
{
    None,
    YEnc,
    UUEncode,
    Base64,
}

/// <summary>Metadata of one decoded article body. The decoded bytes are written to the caller's buffer.</summary>
public sealed class DecodedPart
{
    public BodyEncoding Encoding { get; set; }

    /// <summary>File name from the encoding header (yEnc name= / UU begin line), unsanitized; null when absent.</summary>
    public string? FileName { get; set; }

    /// <summary>Total file size from =ybegin size= (0 = unknown).</summary>
    public long FileSize { get; set; }

    /// <summary>Part number (=ybegin part=), 0 when single-part.</summary>
    public int Part { get; set; }

    /// <summary>Total parts (=ybegin total=, yEnc 1.2+), 0 when unknown.</summary>
    public int Total { get; set; }

    /// <summary>0-based file offset of this part's data (=ypart begin - 1); 0 for single-part; -1 when unknown.</summary>
    public long Offset { get; set; } = -1;

    /// <summary>Declared size of this part's data (=ypart end - begin + 1, or =yend size=), -1 when unknown.</summary>
    public long DeclaredSize { get; set; } = -1;

    /// <summary>Number of decoded bytes written to the output.</summary>
    public int DataLength { get; set; }

    /// <summary>CRC32 of the decoded bytes.</summary>
    public uint ComputedCrc { get; set; }

    /// <summary>pcrc32= (multipart) or crc32= (single part) from =yend, when present.</summary>
    public uint? ExpectedCrc { get; set; }

    /// <summary>crc32= of the whole file given on a multipart =yend line, when present.</summary>
    public uint? FileCrc { get; set; }

    /// <summary>A trailer (=yend / UU "end") was found.</summary>
    public bool HasTrailer { get; set; }

    public bool CrcMismatch => ExpectedCrc.HasValue && ExpectedCrc.Value != ComputedCrc;

    /// <summary>Data length differs from the declared size.</summary>
    public bool SizeMismatch => DeclaredSize >= 0 && DeclaredSize != DataLength;

    /// <summary>Non-fatal problems ("missing =yend", "crc mismatch", ...).</summary>
    public List<string> Warnings { get; } = new();
}
