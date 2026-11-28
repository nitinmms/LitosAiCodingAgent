using System.IO.Compression;
using System.Text;
using System.Xml;
using static Litos.Office.PackageChecks;

namespace Litos.Office.Word;

/// <summary>
/// The check every Word document passes before the Open XML SDK parses it (design §2, spec §7:
/// "flag unsupported fields, tracked changes and embedded objects"). Only a plain, macro-free
/// .docx with no tracked changes, no embedded objects and nothing that pulls content in from
/// outside the file. Like <see cref="Excel.WorkbookGate"/> it reads the package with
/// <see cref="ZipArchive"/> and DTD-free XML readers only, and every refusal is a sentence naming the
/// file and what to do in Word.
/// </summary>
public static class WordGate
{
    public const string MainDocumentContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
    public const string AttachedTemplateRelationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/attachedTemplate";
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    /// <summary>Fields that fetch content from outside the document when Word updates them.</summary>
    private static readonly HashSet<string> OutsideFields = new(StringComparer.OrdinalIgnoreCase)
        { "INCLUDETEXT", "INCLUDEPICTURE", "INCLUDE", "IMPORT", "LINK", "DDE", "DDEAUTO" };

    /// <summary>Fields Word recomputes by itself, which belong in every report as they are.</summary>
    private static readonly HashSet<string> KeptFields = new(StringComparer.OrdinalIgnoreCase)
        { "PAGE", "NUMPAGES", "SECTIONPAGES", "SECTION", "DATE", "TIME", "HYPERLINK", "TOC", "PAGEREF" };

    private static readonly HashSet<string> TrackedChangeElements = new(StringComparer.Ordinal)
    {
        "ins", "del", "moveFrom", "moveTo", "cellIns", "cellDel", "cellMerge",
        "rPrChange", "pPrChange", "sectPrChange", "tblPrChange", "tblGridChange", "trPrChange", "tcPrChange", "numberingChange",
    };

    public static GateResult Check(byte[] bytes, string fileName, OfficeLimits? limits = null)
    {
        limits ??= OfficeLimits.Default;
        var findings = new List<Finding>();
        var name = Path.GetFileName(fileName);

        if (!string.Equals(Path.GetExtension(fileName), ".docx", StringComparison.OrdinalIgnoreCase))
            return Refuse(findings, "not_docx",
                $"{name} isn't a .docx document. Litos only reads Word .docx files (not .docm, .dotx or .doc) for now.");

        if (bytes.LongLength > limits.MaxFileBytes)
            return Refuse(findings, "too_large",
                $"{name} is {bytes.LongLength / (1024 * 1024)} MB, over the {limits.MaxFileBytes / (1024 * 1024)} MB limit for a document Litos learns from.");

        if (IsOleCompound(bytes))
            return Refuse(findings, "encrypted_or_legacy",
                $"{name} is password-protected or saved in the old Word format. Open it in Word, remove the password, and save it as a normal .docx.");

        var zip = TryOpen(bytes);
        if (zip is null)
            return Refuse(findings, "not_a_document", $"{name} isn't a valid Word document (the file may be damaged).");

        using (zip)
        {
            switch (ExpansionProblem(zip, limits))
            {
                case "too_many_parts":
                    return Refuse(findings, "too_many_parts", $"{name} has an unusually large number of internal parts, so Litos won't open it.");
                case { } code:
                    return Refuse(findings, code, $"{name} expands to far more data than its size suggests, so Litos won't open it.");
            }

            var hasDocument = false;
            foreach (var entry in zip.Entries)
            {
                var path = PathOf(entry);
                if (path.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase))
                    hasDocument = true;
                else if (path.Equals("EncryptedPackage", StringComparison.OrdinalIgnoreCase))
                    return Refuse(findings, "encrypted_or_legacy", $"{name} is password-protected. Open it in Word, remove the password, and save it again.");
                else if (path.Equals("word/vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                    return Refuse(findings, "macros", $"{name} contains macros. Litos only reads documents without macros; save a copy as a plain .docx.");
                else if (path.StartsWith("word/embeddings/", StringComparison.OrdinalIgnoreCase)
                         || path.StartsWith("word/activeX/", StringComparison.OrdinalIgnoreCase))
                    return Refuse(findings, "embedded_objects",
                        $"{name} contains embedded objects or controls (such as an embedded spreadsheet), which Litos doesn't open. Save a copy without them.");
            }

            if (!hasDocument)
                return Refuse(findings, "not_a_document", $"{name} isn't a valid Word document (it has no document part).");

            var types = zip.GetEntry("[Content_Types].xml") is { } typesEntry ? ReadBounded(typesEntry) : null;
            var typesText = types is null ? "" : Encoding.UTF8.GetString(types);
            if (typesText.Contains("macroEnabled", StringComparison.OrdinalIgnoreCase))
                return Refuse(findings, "macros", $"{name} is a macro-enabled document. Litos only reads documents without macros.");
            if (typesText.Contains("wordprocessingml.template.main", StringComparison.OrdinalIgnoreCase))
                return Refuse(findings, "not_docx", $"{name} is a Word template. Create a document from it, fill it in, and save that as a .docx.");
            if (!typesText.Contains(MainDocumentContentType, StringComparison.OrdinalIgnoreCase))
                return Refuse(findings, "not_a_document", $"{name} isn't a valid Word document (its main part has the wrong type).");

            foreach (var rels in zip.Entries.Where(e => e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
            {
                var external = ReadBounded(rels) is { } xml ? ExternalRelationshipTypes(xml) : null;
                if (external is null)
                    return Refuse(findings, "not_a_document", $"{name} has a damaged internal part, so Litos won't open it.");
                foreach (var type in external)
                {
                    if (type.Equals(AttachedTemplateRelationship, StringComparison.OrdinalIgnoreCase))
                        AddOnce(findings, Finding.Warning("attached_template",
                            $"{name} is linked to a Word template file. Litos drops that link from the report it stores; the styles in the document itself are kept."));
                    else
                        return Refuse(findings, "external_links",
                            $"{name} refers to files or addresses outside the document (a linked picture or file). Litos doesn't follow external links; insert the picture itself, or remove the link, and save again.");
                }
            }

            var paragraphs = 0;
            foreach (var entry in zip.Entries.Where(IsContentPart))
            {
                var problem = InspectContent(entry, name, findings, ref paragraphs, limits);
                if (problem is not null)
                    return problem;
            }

            if (zip.Entries.Any(e => PathOf(e).Equals("word/comments.xml", StringComparison.OrdinalIgnoreCase)))
                AddOnce(findings, Finding.Warning("comments", $"{name} has comments. They aren't kept in the report Litos stores."));
        }

        return new GateResult(true, findings);
    }

    /// <summary>The parts whose text appears on the page: the body, headers, footers and notes.</summary>
    internal static bool IsContentPart(ZipArchiveEntry entry)
    {
        var path = PathOf(entry);
        if (!path.StartsWith("word/", StringComparison.OrdinalIgnoreCase) || !path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            || path.IndexOf('/', 5) >= 0)
            return false;
        var file = path[5..^4].ToLowerInvariant();
        return file is "document" or "footnotes" or "endnotes" || file.StartsWith("header", StringComparison.Ordinal) || file.StartsWith("footer", StringComparison.Ordinal);
    }

    private static GateResult? InspectContent(ZipArchiveEntry entry, string name, List<Finding> findings, ref int paragraphs, OfficeLimits limits)
    {
        var xml = ReadBounded(entry);
        if (xml is null)
            return Refuse(findings, "too_large", $"{name} has more text than Litos inspects in one document, so it won't open it.");

        // Complex fields can nest, and their instruction text can be split over several runs.
        var fields = new Stack<FieldInstruction>();
        var previous = '\0';
        try
        {
            using var reader = XmlOf(xml);
            // ReadElementContentAsString already moves to the next node; that node must still be
            // inspected, so the loop doesn't Read() past it.
            var positioned = false;
            while (positioned || reader.Read())
            {
                positioned = false;
                if (reader.NodeType == XmlNodeType.EndElement && reader.NamespaceURI == W && reader.LocalName == "p")
                {
                    previous = '\0';
                    continue;
                }
                if (reader.NodeType != XmlNodeType.Element || reader.NamespaceURI != W)
                    continue;

                switch (reader.LocalName)
                {
                    case var local when TrackedChangeElements.Contains(local):
                        return Refuse(findings, "tracked_changes",
                            $"{name} has tracked changes. In Word, accept or reject all changes (Review → Accept → Accept All Changes) and save again.");
                    case "object":
                        return Refuse(findings, "embedded_objects",
                            $"{name} contains an embedded object, which Litos doesn't open. Save a copy without it.");
                    case "altChunk":
                        return Refuse(findings, "outside_content",
                            $"{name} imports content from another file (an alternative-format chunk). Copy that content into the document itself and save again.");
                    case "p":
                        if (++paragraphs > limits.MaxParagraphs)
                            return Refuse(findings, "too_large", $"{name} has more than {limits.MaxParagraphs:N0} paragraphs, over Litos's limit for a report.");
                        break;
                    case "fldSimple":
                        if (CheckField(reader.GetAttribute("instr", W), name, findings) is { } refused)
                            return refused;
                        break;
                    case "fldChar":
                        var kind = reader.GetAttribute("fldCharType", W);
                        if (kind == "begin")
                            fields.Push(new FieldInstruction());
                        else if (kind is "separate" or "end" && fields.Count > 0)
                        {
                            // The instruction is complete at "separate", or at "end" when there is no result.
                            var field = fields.Peek();
                            if (!field.Checked && CheckField(field.Code.ToString(), name, findings) is { } fieldRefused)
                                return fieldRefused;
                            field.Checked = true;
                            if (kind == "end")
                                fields.Pop();
                        }
                        break;
                    case "instrText":
                        var code = reader.ReadElementContentAsString();
                        positioned = true;
                        if (fields.Count > 0 && !fields.Peek().Checked)
                            fields.Peek().Code.Append(code);
                        break;
                    case "t":
                        var text = reader.ReadElementContentAsString();
                        positioned = true;
                        foreach (var c in text)
                        {
                            if (c == '{' && previous == '{' || c == '}' && previous == '}')
                                return Refuse(findings, "placeholder_text",
                                    $"{name} already contains \"{{{{\" or \"}}}}\", which Litos uses for its own placeholders. Remove those characters and save again.");
                            previous = c;
                        }
                        break;
                }
            }
        }
        catch (XmlException)
        {
            return Refuse(findings, "not_a_document", $"{name} has a damaged internal part, so Litos won't open it.");
        }
        return null;
    }

    private static GateResult? CheckField(string? instruction, string name, List<Finding> findings)
    {
        var keyword = (instruction ?? "").Trim().Split([' ', '\t', '\\'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (keyword is null || KeptFields.Contains(keyword))
            return null;
        if (OutsideFields.Contains(keyword))
            return Refuse(findings, "outside_content",
                $"{name} has a {keyword.ToUpperInvariant()} field, which pulls in content from outside the document. Litos doesn't follow it: " +
                "select the field in Word, press Ctrl+Shift+F9 to turn it into plain text, and save again.");
        AddOnce(findings, Finding.Warning("fixed_field:" + keyword.ToUpperInvariant(),
            $"{name} has {keyword.ToUpperInvariant()} fields. Their current text is kept as fixed text in every report."));
        return null;
    }

    private sealed class FieldInstruction
    {
        public StringBuilder Code { get; } = new();

        public bool Checked { get; set; }
    }

    private static void AddOnce(List<Finding> findings, Finding finding)
    {
        if (!findings.Any(f => f.Code == finding.Code))
            findings.Add(finding);
    }
}
