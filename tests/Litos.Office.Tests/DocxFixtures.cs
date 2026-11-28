using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Litos.Office.Word;

namespace Litos.Office.Tests;

/// <summary>
/// Word documents built in memory with the Open XML SDK, so each test states exactly what is in
/// the file: text split over runs, headers and footers, tables, and every hostile construct the gate
/// must refuse. Nothing on disk, no checked-in binaries.
/// </summary>
internal sealed class DocxBuilder
{
    private readonly List<OpenXmlElement> _body = [];
    private List<OpenXmlElement>? _header;
    private List<OpenXmlElement>? _footer;

    public WordprocessingDocumentType Type { get; set; } = WordprocessingDocumentType.Document;
    public string? AttachedTemplate { get; set; }
    public string? LinkedImage { get; set; }
    public bool Comments { get; set; }
    public bool AltChunk { get; set; }
    public bool EmbeddedWorkbook { get; set; }

    /// <summary>A paragraph with one run per string, so a test can split text exactly as Word might.</summary>
    public DocxBuilder P(params string[] runs) => Add(DocxFixtures.Para(runs));

    public DocxBuilder Table(params string[][] rows) => Add(DocxFixtures.Table(rows));

    public DocxBuilder Add(params OpenXmlElement[] elements)
    {
        _body.AddRange(elements);
        return this;
    }

    public DocxBuilder Header(params OpenXmlElement[] elements)
    {
        (_header ??= []).AddRange(elements);
        return this;
    }

    public DocxBuilder Footer(params OpenXmlElement[] elements)
    {
        (_footer ??= []).AddRange(elements);
        return this;
    }

    public byte[] Build()
    {
        using var stream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(stream, Type))
        {
            var main = doc.AddMainDocumentPart();
            var body = new Body(_body.Select(e => e.CloneNode(true)));
            var section = new SectionProperties();

            if (_header is not null)
            {
                var part = main.AddNewPart<HeaderPart>();
                part.Header = new Header(_header.Select(e => e.CloneNode(true)));
                section.Append(new HeaderReference { Type = HeaderFooterValues.Default, Id = main.GetIdOfPart(part) });
            }
            if (_footer is not null)
            {
                var part = main.AddNewPart<FooterPart>();
                part.Footer = new Footer(_footer.Select(e => e.CloneNode(true)));
                section.Append(new FooterReference { Type = HeaderFooterValues.Default, Id = main.GetIdOfPart(part) });
            }
            if (AttachedTemplate is not null)
            {
                var settings = main.AddNewPart<DocumentSettingsPart>();
                var link = settings.AddExternalRelationship(WordGate.AttachedTemplateRelationship, new Uri(AttachedTemplate));
                settings.Settings = new Settings(new AttachedTemplate { Id = link.Id });
            }
            if (LinkedImage is not null)
                main.AddExternalRelationship("http://schemas.openxmlformats.org/officeDocument/2006/relationships/image", new Uri(LinkedImage));
            if (Comments)
            {
                var part = main.AddNewPart<WordprocessingCommentsPart>();
                part.Comments = new Comments(new Comment(new Paragraph(new Run(new Text("check this")))) { Id = "0", Author = "Reviewer" });
            }
            if (AltChunk)
            {
                var chunk = main.AddAlternativeFormatImportPart(AlternativeFormatImportPartType.Html);
                chunk.FeedData(new MemoryStream(Encoding.UTF8.GetBytes("<html><body>imported</body></html>")));
                body.Append(new AltChunk { Id = main.GetIdOfPart(chunk) });
            }
            if (EmbeddedWorkbook)
            {
                var part = main.AddEmbeddedPackagePart(EmbeddedPackagePartType.Xlsx);
                part.FeedData(new MemoryStream(XlsxFixtures.Clean()));
            }

            body.Append(section);
            main.Document = new Document(body);
            main.Document.Save();
        }
        return stream.ToArray();
    }
}

internal static class DocxFixtures
{
    public static DocxBuilder New() => new();

    public static byte[] Clean() => New().P("Monthly report").Build();

    public static Run R(string text, bool bold = false)
    {
        var run = new Run();
        if (bold)
            run.Append(new RunProperties(new Bold()));
        run.Append(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
        return run;
    }

    public static Paragraph Para(params string[] runs) => new(runs.Select(t => R(t)));

    public static Table Table(params string[][] rows) =>
        new([new TableProperties(new TableStyle { Val = "TableGrid" }),
            new TableGrid(Enumerable.Range(0, rows.Max(r => r.Length)).Select(_ => new GridColumn { Width = "2000" })),
            .. rows.Select(cells => new TableRow(cells.Select(c => new TableCell(Para(c)))))]);

    /// <summary>A simple field (<c>w:fldSimple</c>) showing <paramref name="result"/>.</summary>
    public static Paragraph SimpleField(string instruction, string result = "x") =>
        new(new SimpleField(R(result)) { Instruction = instruction });

    /// <summary>A complex field whose instruction is spread over one run per piece, as Word does.</summary>
    public static Paragraph ComplexField(string result, params string[] instructionPieces) =>
        new([new Run(new FieldChar { FieldCharType = FieldCharValues.Begin }),
            .. instructionPieces.Select(p => new Run(new FieldCode(p) { Space = SpaceProcessingModeValues.Preserve })),
            new Run(new FieldChar { FieldCharType = FieldCharValues.Separate }),
            R(result),
            new Run(new FieldChar { FieldCharType = FieldCharValues.End })]);

    public static Paragraph TrackedInsert() =>
        new(new InsertedRun(R("added")) { Id = "1", Author = "Editor" });

    public static Paragraph TrackedDelete() =>
        new(new DeletedRun(new Run(new DeletedText("removed"))) { Id = "2", Author = "Editor" });

    public static Paragraph FormattingChange() =>
        new(new Run(
            new RunProperties(new Bold(), new RunPropertiesChange(new PreviousRunProperties()) { Id = "3", Author = "Editor" }),
            new Text("bolded")));

    public static Paragraph EmbeddedObject() => new(new Run(new EmbeddedObject()));
}
