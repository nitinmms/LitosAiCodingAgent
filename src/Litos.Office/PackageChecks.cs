using System.IO.Compression;
using System.Xml;

namespace Litos.Office;

public sealed record GateResult(bool Ok, IReadOnlyList<Finding> Findings)
{
    public string? FirstError => Findings.FirstOrDefault(f => f.Severity == FindingSeverity.Error)?.Message;
}

/// <summary>
/// The package-level checks every Office gate shares (spec §11): ZIP expansion limits, bounded
/// reads of XML parts with DTDs prohibited, and relationships that point outside the package. The
/// gates own the wording, because a person needs to hear "workbook" or "document", and what to do in
/// Excel or Word.
/// </summary>
internal static class PackageChecks
{
    private static readonly byte[] OleMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    /// <summary>Entries this large are checked for an excessive compression ratio; small parts
    /// (a sharedStrings full of repeats) legitimately compress very well.</summary>
    private const long RatioCheckFloor = 1024 * 1024;

    /// <summary>The most of one XML part a gate reads to inspect it.</summary>
    internal const int MaxInspectedXmlBytes = 4 * 1024 * 1024;

    internal static readonly XmlReaderSettings SafeXml = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxInspectedXmlBytes,
    };

    /// <summary>An OLE compound file: an encrypted OOXML package or a legacy .xls/.doc.</summary>
    public static bool IsOleCompound(byte[] bytes) => bytes.AsSpan().StartsWith(OleMagic);

    public static ZipArchive? TryOpen(byte[] bytes)
    {
        try
        {
            return new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>"too_many_parts" or "expands_too_far" when the package breaks a limit, else null.
    /// Uses the declared sizes; <see cref="ReadBounded"/> counts real bytes for the parts read.</summary>
    public static string? ExpansionProblem(ZipArchive zip, OfficeLimits limits)
    {
        if (zip.Entries.Count > limits.MaxZipEntries)
            return "too_many_parts";
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            total += entry.Length;
            if (total > limits.MaxUncompressedBytes)
                return "expands_too_far";
            if (entry.Length > RatioCheckFloor && entry.Length / Math.Max(entry.CompressedLength, 1) > limits.MaxCompressionRatio)
                return "expands_too_far";
        }
        return null;
    }

    public static string PathOf(ZipArchiveEntry entry) => entry.FullName.Replace('\\', '/');

    /// <summary>Reads at most <see cref="MaxInspectedXmlBytes"/> of a part, counting the bytes
    /// actually produced rather than trusting the declared size. Null when it is larger.</summary>
    public static byte[]? ReadBounded(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > MaxInspectedXmlBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Opens an XML part's bytes for reading. From bytes, not a string: Office parts start
    /// with a UTF-8 byte-order mark, which the reader handles itself but rejects as text before the
    /// declaration.</summary>
    public static XmlReader XmlOf(byte[] xml) => XmlReader.Create(new MemoryStream(xml, writable: false), SafeXml);

    /// <summary>The type of every relationship in a .rels part that points outside the package and
    /// is not an ordinary hyperlink (a hyperlink is just text to Litos and is never followed). Null
    /// when the part isn't readable XML.</summary>
    public static IReadOnlyList<string>? ExternalRelationshipTypes(byte[] xml)
    {
        var types = new List<string>();
        try
        {
            using var reader = XmlOf(xml);
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Relationship")
                    continue;
                var external = string.Equals(reader.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase);
                var type = reader.GetAttribute("Type") ?? "";
                if (external && !type.EndsWith("/hyperlink", StringComparison.OrdinalIgnoreCase))
                    types.Add(type);
            }
            return types;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    public static GateResult Refuse(List<Finding> findings, string code, string message)
    {
        findings.Add(Finding.Error(code, message));
        return new GateResult(false, findings);
    }
}
