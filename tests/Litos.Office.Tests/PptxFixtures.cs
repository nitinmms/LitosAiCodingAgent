using System.IO.Compression;
using System.Security;
using System.Text;

namespace Litos.Office.Tests;

/// <summary>
/// Decks built in memory as raw PresentationML (PowerPoint design §6): a theme, one master and one
/// layout written out once, then slides made of text boxes and tables, so each test states exactly
/// what is on each slide, and every deck passes the Open XML validator.
/// </summary>
internal sealed class PptxBuilder
{
    public const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    public const string P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    public const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    public const long SlideHeight = 6858000;
    public const long RowHeight = 370840;

    private readonly List<List<string>> _slides = [];
    private readonly List<(string Name, string Content)> _extraEntries = [];
    private int _nextId = 2;

    public string MainContentType { get; set; } = "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml";
    public string? LinkedImage { get; set; }

    public PptxBuilder Slide()
    {
        _slides.Add([]);
        return this;
    }

    private List<string> Current => _slides.Count > 0 ? _slides[^1] : Slide()._slides[^1];

    /// <summary>A text box with one paragraph per array, one run per string. A run written as
    /// "**text**" is bold.</summary>
    public PptxBuilder Text(params string[][] paragraphs) => TextAt(457200, paragraphs);

    public PptxBuilder TextAt(long top, params string[][] paragraphs)
    {
        var id = _nextId++;
        Current.Add($"""<p:sp><p:nvSpPr><p:cNvPr id="{id}" name="TextBox {id}"/><p:cNvSpPr txBox="1"/><p:nvPr/></p:nvSpPr><p:spPr><a:xfrm><a:off x="457200" y="{top}"/><a:ext cx="8229600" cy="914400"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr><p:txBody><a:bodyPr wrap="square"/><a:lstStyle/>{string.Concat(paragraphs.Select(Paragraph))}</p:txBody></p:sp>""");
        return this;
    }

    /// <summary>A table at <paramref name="top"/>, each row <see cref="RowHeight"/> high.</summary>
    public PptxBuilder Table(params string[][] rows) => TableAt(1371600, rows);

    public PptxBuilder TableAt(long top, params string[][] rows) => RawTable(top, string.Concat(rows.Select(Row)), rows.Max(r => r.Length), rows.Length);

    public PptxBuilder RawTable(long top, string rowsXml, int columns, int rowCount)
    {
        var id = _nextId++;
        var grid = string.Concat(Enumerable.Range(0, columns).Select(_ => "<a:gridCol w=\"3048000\"/>"));
        Current.Add($"""<p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id="{id}" name="Table {id}"/><p:cNvGraphicFramePr><a:graphicFrameLocks noGrp="1"/></p:cNvGraphicFramePr><p:nvPr/></p:nvGraphicFramePr><p:xfrm><a:off x="457200" y="{top}"/><a:ext cx="{3048000L * columns}" cy="{RowHeight * rowCount}"/></p:xfrm><a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/table"><a:tbl><a:tblPr firstRow="1" bandRow="1"/><a:tblGrid>{grid}</a:tblGrid>{rowsXml}</a:tbl></a:graphicData></a:graphic></p:graphicFrame>""");
        return this;
    }

    /// <summary>Anything else on the current slide, as raw XML inside the shape tree.</summary>
    public PptxBuilder Raw(string xml)
    {
        Current.Add(xml.Replace("{id}", (_nextId++).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        return this;
    }

    public PptxBuilder Entry(string name, string content)
    {
        _extraEntries.Add((name, content));
        return this;
    }

    public static string Row(string[] cells) =>
        $"<a:tr h=\"{RowHeight}\">{string.Concat(cells.Select(c => $"<a:tc><a:txBody><a:bodyPr/><a:lstStyle/>{Paragraph([c])}</a:txBody><a:tcPr/></a:tc>"))}</a:tr>";

    public static string Paragraph(string[] runs) => "<a:p>" + string.Concat(runs.Select(Run)) + "<a:endParaRPr lang=\"en-US\" dirty=\"0\"/></a:p>";

    public static string Run(string text)
    {
        var bold = text.Length > 4 && text.StartsWith("**", StringComparison.Ordinal) && text.EndsWith("**", StringComparison.Ordinal);
        var body = bold ? text[2..^2] : text;
        return $"<a:r><a:rPr lang=\"en-US\"{(bold ? " b=\"1\"" : "")} dirty=\"0\"/><a:t>{SecurityElement.Escape(body)}</a:t></a:r>";
    }

    public byte[] Build()
    {
        if (_slides.Count == 0)
            Slide();
        var entries = new List<(string, string)>
        {
            ("[Content_Types].xml", ContentTypes()),
            ("_rels/.rels", Rels(("rId1", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument", "ppt/presentation.xml", false))),
            ("ppt/presentation.xml", Presentation()),
            ("ppt/_rels/presentation.xml.rels", Rels([
                ("rIdMaster", R + "/slideMaster", "slideMasters/slideMaster1.xml", false),
                ("rIdTheme", R + "/theme", "theme/theme1.xml", false),
                .. _slides.Select((_, i) => ($"rIdS{i + 1}", R + "/slide", $"slides/slide{i + 1}.xml", false))])),
            ("ppt/theme/theme1.xml", Theme),
            ("ppt/slideMasters/slideMaster1.xml", Master),
            ("ppt/slideMasters/_rels/slideMaster1.xml.rels", Rels(("rId1", R + "/slideLayout", "../slideLayouts/slideLayout1.xml", false), ("rId2", R + "/theme", "../theme/theme1.xml", false))),
            ("ppt/slideLayouts/slideLayout1.xml", Layout),
            ("ppt/slideLayouts/_rels/slideLayout1.xml.rels", Rels(("rId1", R + "/slideMaster", "../slideMasters/slideMaster1.xml", false))),
        };
        for (var i = 0; i < _slides.Count; i++)
        {
            entries.Add(($"ppt/slides/slide{i + 1}.xml", SlideXml(_slides[i])));
            var rels = new List<(string, string, string, bool)> { ("rId1", R + "/slideLayout", "../slideLayouts/slideLayout1.xml", false) };
            if (i == 0 && LinkedImage is not null)
                rels.Add(("rIdLink", R + "/image", LinkedImage, true));
            entries.Add(($"ppt/slides/_rels/slide{i + 1}.xml.rels", Rels([.. rels])));
        }
        entries.AddRange(_extraEntries);

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        return stream.ToArray();
    }

    private string ContentTypes()
    {
        var slides = string.Concat(_slides.Select((_, i) => $"<Override PartName=\"/ppt/slides/slide{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slide+xml\"/>"));
        return $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/ppt/presentation.xml" ContentType="{MainContentType}"/><Override PartName="/ppt/theme/theme1.xml" ContentType="application/vnd.openxmlformats-officedocument.theme+xml"/><Override PartName="/ppt/slideMasters/slideMaster1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml"/><Override PartName="/ppt/slideLayouts/slideLayout1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml"/>{slides}</Types>""";
    }

    private string Presentation()
    {
        var ids = string.Concat(_slides.Select((_, i) => $"<p:sldId id=\"{256 + i}\" r:id=\"rIdS{i + 1}\"/>"));
        return $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><p:presentation xmlns:a="{A}" xmlns:r="{R}" xmlns:p="{P}"><p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rIdMaster"/></p:sldMasterIdLst><p:sldIdLst>{ids}</p:sldIdLst><p:sldSz cx="12192000" cy="{SlideHeight}"/><p:notesSz cx="6858000" cy="9144000"/></p:presentation>""";
    }

    private static string SlideXml(List<string> shapes) =>
        $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><p:sld xmlns:a="{A}" xmlns:r="{R}" xmlns:p="{P}"><p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>{string.Concat(shapes)}</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>""";

    private static string Rels(params (string Id, string Type, string Target, bool External)[] rels) =>
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">"""
        + string.Concat(rels.Select(r => $"<Relationship Id=\"{r.Id}\" Type=\"{r.Type}\" Target=\"{SecurityElement.Escape(r.Target)}\"{(r.External ? " TargetMode=\"External\"" : "")}/>"))
        + "</Relationships>";

    private const string Tree = """<p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/></p:spTree></p:cSld>""";

    private static readonly string Master =
        $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><p:sldMaster xmlns:a="{A}" xmlns:r="{R}" xmlns:p="{P}">{Tree}<p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/><p:sldLayoutIdLst><p:sldLayoutId id="2147483649" r:id="rId1"/></p:sldLayoutIdLst><p:txStyles><p:titleStyle/><p:bodyStyle/><p:otherStyle/></p:txStyles></p:sldMaster>""";

    private static readonly string Layout =
        $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><p:sldLayout xmlns:a="{A}" xmlns:r="{R}" xmlns:p="{P}" type="blank" preserve="1">{Tree.Replace("<p:cSld>", "<p:cSld name=\"Blank\">", StringComparison.Ordinal)}<p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>""";

    private static string Colour(string name, string value) => $"<a:{name}><a:srgbClr val=\"{value}\"/></a:{name}>";

    private static string Three(string xml) => xml + xml + xml;

    private static readonly string Theme =
        $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><a:theme xmlns:a="{A}" name="Office"><a:themeElements><a:clrScheme name="Office"><a:dk1><a:sysClr val="windowText" lastClr="000000"/></a:dk1><a:lt1><a:sysClr val="window" lastClr="FFFFFF"/></a:lt1>{Colour("dk2", "44546A")}{Colour("lt2", "E7E6E6")}{Colour("accent1", "4472C4")}{Colour("accent2", "ED7D31")}{Colour("accent3", "A5A5A5")}{Colour("accent4", "FFC000")}{Colour("accent5", "5B9BD5")}{Colour("accent6", "70AD47")}{Colour("hlink", "0563C1")}{Colour("folHlink", "954F72")}</a:clrScheme><a:fontScheme name="Office"><a:majorFont><a:latin typeface="Calibri Light"/><a:ea typeface=""/><a:cs typeface=""/></a:majorFont><a:minorFont><a:latin typeface="Calibri"/><a:ea typeface=""/><a:cs typeface=""/></a:minorFont></a:fontScheme><a:fmtScheme name="Office"><a:fillStyleLst>{Three("<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>")}</a:fillStyleLst><a:lnStyleLst>{Three("<a:ln w=\"6350\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln>")}</a:lnStyleLst><a:effectStyleLst>{Three("<a:effectStyle><a:effectLst/></a:effectStyle>")}</a:effectStyleLst><a:bgFillStyleLst>{Three("<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>")}</a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>""";
}

internal static class PptxFixtures
{
    public static PptxBuilder New() => new();

    public static byte[] Clean() => New().Text(["Monthly review"]).Build();

    /// <summary>The spec's §6 sales example as a deck: a title slide, a KPI slide whose total is
    /// split over two runs and whose month is bold, and a table slide with a totals row.</summary>
    public static PptxBuilder SalesDeck() => New()
        .Slide().Text(["Monthly management review"])
        .Slide().Text(["Regional sales: ", "**November 2026**"], ["Completed sales came to ₹6", "00.00 across ", "2 regions."])
        .Slide().Text(["Sales by region"]).Table(["Region", "Total Sales"], ["North", "₹400.00"], ["South", "₹200.00"], ["Grand Total", "₹600.00"]);

    public const string ChartFrame =
        """<p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id="{id}" name="Chart {id}"/><p:cNvGraphicFramePr/><p:nvPr/></p:nvGraphicFramePr><p:xfrm><a:off x="0" y="0"/><a:ext cx="100" cy="100"/></p:xfrm><a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/chart"><c:chart xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" r:id="rIdChart"/></a:graphicData></a:graphic></p:graphicFrame>""";

    public const string OleFrame =
        """<p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id="{id}" name="Object {id}"/><p:cNvGraphicFramePr/><p:nvPr/></p:nvGraphicFramePr><p:xfrm><a:off x="0" y="0"/><a:ext cx="100" cy="100"/></p:xfrm><a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/presentationml/2006/ole"><p:oleObj r:id="rIdOle" progId="Excel.Sheet.12"/></a:graphicData></a:graphic></p:graphicFrame>""";

    public const string SmartArtFrame =
        """<p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id="{id}" name="Diagram {id}"/><p:cNvGraphicFramePr/><p:nvPr/></p:nvGraphicFramePr><p:xfrm><a:off x="0" y="0"/><a:ext cx="100" cy="100"/></p:xfrm><a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/diagram"><dgm:relIds xmlns:dgm="http://schemas.openxmlformats.org/drawingml/2006/diagram" r:dm="rId7" r:lo="rId8" r:qs="rId9" r:cs="rId10"/></a:graphicData></a:graphic></p:graphicFrame>""";

    /// <summary>A text box whose paragraph has a slide-number field between two runs.</summary>
    public const string SlideNumberBox =
        """<p:sp><p:nvSpPr><p:cNvPr id="{id}" name="Footer {id}"/><p:cNvSpPr txBox="1"/><p:nvPr/></p:nvSpPr><p:spPr><a:xfrm><a:off x="0" y="6000000"/><a:ext cx="2000000" cy="300000"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr><p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang="en-US"/><a:t>Slide </a:t></a:r><a:fld id="{B6F15528-21DE-4FAA-801E-634DDDAF4B2B}" type="slidenum"><a:rPr lang="en-US"/><a:t>3</a:t></a:fld><a:r><a:rPr lang="en-US"/><a:t> of the review</a:t></a:r><a:br><a:rPr lang="en-US"/></a:br><a:r><a:rPr lang="en-US"/><a:t>Confidential</a:t></a:r></a:p></p:txBody></p:sp>""";
}
