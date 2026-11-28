using System.IO.Compression;
using System.Text;
using System.Xml;
using static Litos.Office.PackageChecks;

namespace Litos.Office.Pptx;

/// <summary>
/// The check every deck passes before the Open XML SDK parses it (PowerPoint design §2, spec §7
/// and §11): a plain, macro-free .pptx with no charts (decision 1: never this month's text beside
/// last month's chart), no embedded or linked objects, and no text that collides with Litos's
/// placeholders. Like the other gates it reads the package with <see cref="ZipArchive"/> and
/// DTD-free XML readers only, and every refusal is a sentence naming the file and what to do.
/// </summary>
public static class PresentationGate
{
    public const string MainContentType = "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml";
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string ChartUri = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private const string ChartExUri = "http://schemas.microsoft.com/office/drawing/2014/chartex";
    private const string DiagramUri = "http://schemas.openxmlformats.org/drawingml/2006/diagram";
    private const string OleUri = "http://schemas.openxmlformats.org/presentationml/2006/ole";

    public static GateResult Check(byte[] bytes, string fileName, OfficeLimits? limits = null)
    {
        limits ??= OfficeLimits.Default;
        var findings = new List<Finding>();
        var name = Path.GetFileName(fileName);

        if (!string.Equals(Path.GetExtension(fileName), ".pptx", StringComparison.OrdinalIgnoreCase))
            return Refuse(findings, "not_pptx",
                $"{name} isn't a .pptx deck. Litos only reads PowerPoint .pptx files (not .pptm, .ppsx, .potx or .ppt) for now.");
        if (bytes.LongLength > limits.MaxFileBytes)
            return Refuse(findings, "too_large",
                $"{name} is {bytes.LongLength / (1024 * 1024)} MB, over the {limits.MaxFileBytes / (1024 * 1024)} MB limit for a deck Litos learns from.");
        if (IsOleCompound(bytes))
            return Refuse(findings, "encrypted_or_legacy",
                $"{name} is password-protected or saved in the old PowerPoint format. Open it in PowerPoint, remove the password, and save it as a normal .pptx.");

        var zip = TryOpen(bytes);
        if (zip is null)
            return Refuse(findings, "not_a_presentation", $"{name} isn't a valid PowerPoint deck (the file may be damaged).");

        using (zip)
        {
            switch (ExpansionProblem(zip, limits))
            {
                case "too_many_parts":
                    return Refuse(findings, "too_many_parts", $"{name} has an unusually large number of internal parts, so Litos won't open it.");
                case { } code:
                    return Refuse(findings, code, $"{name} expands to far more data than its size suggests, so Litos won't open it.");
            }

            var paths = zip.Entries.Select(PathOf).ToList();
            bool Under(string folder) => paths.Any(p => p.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
            if (!paths.Contains("ppt/presentation.xml", StringComparer.OrdinalIgnoreCase))
                return Refuse(findings, "not_a_presentation", $"{name} isn't a valid PowerPoint deck (it has no presentation part).");
            if (paths.Contains("EncryptedPackage", StringComparer.OrdinalIgnoreCase))
                return Refuse(findings, "encrypted_or_legacy", $"{name} is password-protected. Open it in PowerPoint, remove the password, and save it again.");
            if (paths.Contains("ppt/vbaProject.bin", StringComparer.OrdinalIgnoreCase))
                return Refuse(findings, "macros", $"{name} contains macros. Litos only reads decks without macros; save a copy as a plain .pptx.");
            // Charts first: a chart's own data sits in ppt/embeddings, and "remove the chart" is the
            // sentence that helps.
            if (Under("ppt/charts/"))
                return Charts(findings, name);
            if (Under("ppt/embeddings/") || Under("ppt/activeX/"))
                return Refuse(findings, "embedded_objects",
                    $"{name} contains embedded objects or controls (such as an embedded spreadsheet), which Litos doesn't open. Save a copy without them.");

            var slides = paths.Count(p => p.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
            if (slides > limits.MaxSlides)
                return Refuse(findings, "too_large", $"{name} has {slides} slides, over Litos's limit of {limits.MaxSlides} for a deck.");

            var types = zip.GetEntry("[Content_Types].xml") is { } typesEntry ? ReadBounded(typesEntry) : null;
            var typesText = types is null ? "" : Encoding.UTF8.GetString(types);
            if (typesText.Contains("macroEnabled", StringComparison.OrdinalIgnoreCase))
                return Refuse(findings, "macros", $"{name} is a macro-enabled deck. Litos only reads decks without macros.");
            if (typesText.Contains("presentationml.template.main", StringComparison.OrdinalIgnoreCase)
                || typesText.Contains("presentationml.slideshow.main", StringComparison.OrdinalIgnoreCase))
                return Refuse(findings, "not_pptx", $"{name} is a PowerPoint template or show. Open it in PowerPoint and save it as a .pptx presentation.");
            if (!typesText.Contains(MainContentType, StringComparison.OrdinalIgnoreCase))
                return Refuse(findings, "not_a_presentation", $"{name} isn't a valid PowerPoint deck (its main part has the wrong type).");

            foreach (var rels in zip.Entries.Where(e => e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
            {
                var external = ReadBounded(rels) is { } xml ? ExternalRelationshipTypes(xml) : null;
                if (external is null)
                    return Refuse(findings, "not_a_presentation", $"{name} has a damaged internal part, so Litos won't open it.");
                if (external.Count > 0)
                    return Refuse(findings, "external_links",
                        $"{name} refers to files or addresses outside the deck (a linked picture, video or file). Litos doesn't follow external links; insert the item itself, or remove it, and save again.");
            }

            foreach (var entry in zip.Entries.Where(IsShapePart))
                if (InspectShapes(entry, name, findings, checkText: IsSlide(entry)) is { } refused)
                    return refused;

            if (Under("ppt/comments/") || paths.Contains("ppt/commentAuthors.xml", StringComparer.OrdinalIgnoreCase))
                AddOnce(findings, Finding.Warning("comments", $"{name} has comments. They aren't kept in the deck Litos stores."));
        }

        return new GateResult(true, findings);
    }

    private static GateResult Charts(List<Finding> findings, string name) =>
        Refuse(findings, "charts",
            $"{name} has a chart. Litos can't update charts yet, and a deck must never show this month's numbers beside last month's chart: " +
            "remove the chart (or replace it with a picture you update yourself) and save again.");

    internal static bool IsSlide(ZipArchiveEntry entry)
    {
        var path = PathOf(entry);
        return path.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Slides, layouts and masters: everything that draws shapes on a slide.</summary>
    private static bool IsShapePart(ZipArchiveEntry entry)
    {
        var path = PathOf(entry);
        return path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
               && (IsSlide(entry) || path.StartsWith("ppt/slideLayouts/slideLayout", StringComparison.OrdinalIgnoreCase)
                   || path.StartsWith("ppt/slideMasters/slideMaster", StringComparison.OrdinalIgnoreCase));
    }

    private static GateResult? InspectShapes(ZipArchiveEntry entry, string name, List<Finding> findings, bool checkText)
    {
        var xml = ReadBounded(entry);
        if (xml is null)
            return Refuse(findings, "too_large", $"{name} has more on one slide than Litos inspects, so it won't open it.");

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
                if (reader.NodeType == XmlNodeType.EndElement && reader.NamespaceURI == A && reader.LocalName == "p")
                {
                    previous = '\0';
                    continue;
                }
                if (reader.NodeType != XmlNodeType.Element)
                    continue;

                if (reader.NamespaceURI == A && reader.LocalName == "graphicData")
                {
                    var uri = reader.GetAttribute("uri") ?? "";
                    if (uri is ChartUri or ChartExUri)
                        return Charts(findings, name);
                    if (uri == OleUri)
                        return Refuse(findings, "embedded_objects", $"{name} contains an embedded or linked object, which Litos doesn't open. Save a copy without it.");
                    if (uri == DiagramUri)
                        AddOnce(findings, Finding.Warning("smartart", $"{name} has SmartArt. It is kept exactly as it is; Litos doesn't update the text inside it."));
                }
                else if (reader.NamespaceURI == P && reader.LocalName is "oleObj" or "control")
                    return Refuse(findings, "embedded_objects", $"{name} contains an embedded object or control, which Litos doesn't open. Save a copy without it.");
                else if (checkText && reader.NamespaceURI == A && reader.LocalName == "t")
                {
                    var text = reader.ReadElementContentAsString();
                    positioned = true;
                    foreach (var c in text)
                    {
                        if (c == '{' && previous == '{' || c == '}' && previous == '}')
                            return Refuse(findings, "placeholder_text",
                                $"{name} already contains \"{{{{\" or \"}}}}\", which Litos uses for its own placeholders. Remove those characters and save again.");
                        previous = c;
                    }
                }
            }
        }
        catch (XmlException)
        {
            return Refuse(findings, "not_a_presentation", $"{name} has a damaged internal part, so Litos won't open it.");
        }
        return null;
    }

    private static void AddOnce(List<Finding> findings, Finding finding)
    {
        if (!findings.Any(f => f.Code == finding.Code))
            findings.Add(finding);
    }
}
