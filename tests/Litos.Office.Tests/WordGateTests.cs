using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Litos.Office.Word;
using static Litos.Office.Tests.DocxFixtures;

namespace Litos.Office.Tests;

/// <summary>
/// The gate every Word document passes before it is parsed (Word design §2, spec §7 and §11: flag
/// unsupported fields, tracked changes and embedded objects; never follow anything outside the
/// file). Refusals have a stable code and a sentence naming the file.
/// </summary>
public class WordGateTests
{
    private static GateResult Check(byte[] bytes, string name = "report.docx", OfficeLimits? limits = null) =>
        WordGate.Check(bytes, name, limits);

    private static void AssertRefused(GateResult result, string code)
    {
        Assert.False(result.Ok);
        var error = Assert.Single(result.Findings, f => f.Severity == FindingSeverity.Error);
        Assert.Equal(code, error.Code);
        Assert.Contains("report.docx", error.Message);
        Assert.Equal(error.Message, result.FirstError);
    }

    [Fact]
    public void ACleanDocument_Passes()
    {
        var result = Check(New().P("Monthly ", "inspection ", "report").Table(["Site", "Faults"], ["Pune", "3"]).Build());

        Assert.True(result.Ok);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public void HeadersFootersAndKeptFields_Pass()
    {
        var bytes = New()
            .P("Body")
            .Header(Para("Acme Ltd"))
            .Footer(ComplexField("1", " PAGE "), SimpleField(" NUMPAGES ", "3"), SimpleField("DATE \\@ \"d MMMM yyyy\""))
            .Build();

        var result = Check(bytes);

        Assert.True(result.Ok);
        Assert.Empty(result.Findings);
    }

    [Theory]
    [InlineData("report.docm")]
    [InlineData("report.doc")]
    [InlineData("report.dotx")]
    [InlineData("report.xlsx")]
    [InlineData("report")]
    public void AnythingButDocx_IsRefusedByExtension(string name)
    {
        var result = Check(Clean(), name);

        Assert.False(result.Ok);
        Assert.Equal("not_docx", result.Findings[0].Code);
    }

    [Fact]
    public void TheExtensionCheck_IgnoresCase()
    {
        Assert.True(Check(Clean(), "REPORT.DOCX").Ok);
    }

    [Fact]
    public void AFileOverTheSizeLimit_IsRefused()
    {
        AssertRefused(Check(Clean(), limits: new OfficeLimits(MaxFileBytes: 100)), "too_large");
    }

    [Fact]
    public void AnEncryptedOrLegacyFile_IsRefused()
    {
        byte[] ole = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0];

        AssertRefused(Check(ole), "encrypted_or_legacy");
    }

    [Fact]
    public void NotAZip_IsRefused()
    {
        AssertRefused(Check("hello"u8.ToArray()), "not_a_document");
    }

    [Fact]
    public void AWorkbookRenamedDocx_IsRefused()
    {
        AssertRefused(Check(XlsxFixtures.Clean()), "not_a_document");
    }

    [Fact]
    public void AnEncryptedPackageEntry_IsRefused()
    {
        AssertRefused(Check(XlsxFixtures.WithEntry(Clean(), "EncryptedPackage", "x")), "encrypted_or_legacy");
    }

    [Fact]
    public void AMacroEnabledDocumentRenamedDocx_IsRefused()
    {
        var bytes = New().P("x").Build();
        var docm = new DocxBuilder { Type = WordprocessingDocumentType.MacroEnabledDocument }.P("x").Build();

        Assert.True(Check(bytes).Ok);
        AssertRefused(Check(docm), "macros");
    }

    [Fact]
    public void AVbaProjectPart_IsRefused()
    {
        AssertRefused(Check(XlsxFixtures.WithEntry(Clean(), "word/vbaProject.bin", "x")), "macros");
    }

    [Fact]
    public void ATemplateRenamedDocx_IsRefused()
    {
        var dotx = new DocxBuilder { Type = WordprocessingDocumentType.Template }.P("x").Build();

        AssertRefused(Check(dotx), "not_docx");
    }

    [Fact]
    public void AnEmbeddedWorkbookPart_IsRefused()
    {
        AssertRefused(Check(new DocxBuilder { EmbeddedWorkbook = true }.P("x").Build()), "embedded_objects");
    }

    [Fact]
    public void AnEmbeddedObjectElement_IsRefused()
    {
        AssertRefused(Check(New().Add(EmbeddedObject()).Build()), "embedded_objects");
    }

    [Fact]
    public void AnObjectRightAfterText_InTheSameRun_IsStillSeen()
    {
        // Reading a w:t moves the XML reader onto the next node; that node must not be skipped.
        var paragraph = new Paragraph(new Run(new Text("x"), new EmbeddedObject()));

        AssertRefused(Check(New().Add(paragraph).Build()), "embedded_objects");
    }

    [Fact]
    public void AnAltChunk_IsRefused()
    {
        AssertRefused(Check(new DocxBuilder { AltChunk = true }.P("x").Build()), "outside_content");
    }

    [Theory]
    [MemberData(nameof(TrackedChanges))]
    public void TrackedChanges_AreRefused(Paragraph change)
    {
        AssertRefused(Check(New().P("x").Add(change).Build()), "tracked_changes");
    }

    public static TheoryData<Paragraph> TrackedChanges() => [TrackedInsert(), TrackedDelete(), FormattingChange()];

    [Fact]
    public void ATrackedChangeInAHeader_IsRefused()
    {
        AssertRefused(Check(New().P("x").Header(TrackedInsert()).Build()), "tracked_changes");
    }

    [Theory]
    [InlineData(" INCLUDETEXT \"C:\\\\secrets.docx\" ")]
    [InlineData("INCLUDEPICTURE \"http://example.com/a.png\" \\d")]
    [InlineData(" LINK Excel.Sheet.12 \"C:\\\\x.xlsx\" ")]
    [InlineData("ddeauto cmd \"/c calc\"")]
    [InlineData("IMPORT x.png")]
    public void SimpleFieldsThatReachOutside_AreRefused(string instruction)
    {
        AssertRefused(Check(New().Add(SimpleField(instruction)).Build()), "outside_content");
    }

    [Fact]
    public void AComplexFieldWhoseInstructionIsSplitOverRuns_IsRefused()
    {
        AssertRefused(Check(New().Add(ComplexField("text", " INCLUDE", "TEXT \"C:\\\\a.docx\" ")).Build()), "outside_content");
    }

    [Fact]
    public void AnOutsideFieldNestedInAnotherField_IsRefused()
    {
        var nested = new Paragraph(
            new Run(new FieldChar { FieldCharType = FieldCharValues.Begin }),
            new Run(new FieldCode(" IF 1 = 1 ") { Space = SpaceProcessingModeValues.Preserve }),
            new Run(new FieldChar { FieldCharType = FieldCharValues.Begin }),
            new Run(new FieldCode(" INCLUDETEXT \"C:\\\\a.docx\" ") { Space = SpaceProcessingModeValues.Preserve }),
            new Run(new FieldChar { FieldCharType = FieldCharValues.End }),
            new Run(new FieldChar { FieldCharType = FieldCharValues.Separate }),
            R("result"),
            new Run(new FieldChar { FieldCharType = FieldCharValues.End }));

        AssertRefused(Check(New().Add(nested).Build()), "outside_content");
    }

    [Fact]
    public void OtherFields_PassWithOneWarningPerKind()
    {
        var bytes = New()
            .Add(SimpleField(" MERGEFIELD Name "), SimpleField(" MERGEFIELD City "), ComplexField("see above", " REF bookmark1 \\h "))
            .Build();

        var result = Check(bytes);

        Assert.True(result.Ok);
        Assert.Equal(["fixed_field:MERGEFIELD", "fixed_field:REF"], result.Findings.Select(f => f.Code));
        Assert.All(result.Findings, f => Assert.Equal(FindingSeverity.Warning, f.Severity));
    }

    [Fact]
    public void ALinkedPicture_IsRefused()
    {
        AssertRefused(Check(new DocxBuilder { LinkedImage = "http://example.com/logo.png" }.P("x").Build()), "external_links");
    }

    [Fact]
    public void AnExternalHyperlink_IsFine()
    {
        var doc = New().P("x").Build();
        using var stream = new MemoryStream();
        stream.Write(doc);
        using (var word = WordprocessingDocument.Open(stream, true))
            word.MainDocumentPart!.AddHyperlinkRelationship(new Uri("https://example.com"), true);

        Assert.True(Check(stream.ToArray()).Ok);
    }

    [Fact]
    public void AnAttachedTemplate_PassesWithAWarning()
    {
        var result = Check(new DocxBuilder { AttachedTemplate = "file:///C:/Templates/Normal.dotm" }.P("x").Build());

        Assert.True(result.Ok);
        Assert.Equal("attached_template", Assert.Single(result.Findings).Code);
    }

    [Fact]
    public void Comments_PassWithAWarning()
    {
        var result = Check(new DocxBuilder { Comments = true }.P("x").Build());

        Assert.True(result.Ok);
        Assert.Equal("comments", Assert.Single(result.Findings).Code);
    }

    [Theory]
    [InlineData("Total {{x}}")]
    [InlineData("Total }}")]
    public void PlaceholderBraces_AreRefused(string text)
    {
        AssertRefused(Check(New().P(text).Build()), "placeholder_text");
    }

    [Fact]
    public void PlaceholderBracesSplitOverRuns_AreRefused()
    {
        AssertRefused(Check(New().P("Total {", "{x}").Build()), "placeholder_text");
    }

    [Fact]
    public void SingleBraces_AndBracesInSeparateParagraphs_Pass()
    {
        Assert.True(Check(New().P("a { b } c").P("{").P("{").Build()).Ok);
    }

    [Fact]
    public void TooManyParagraphs_IsRefused()
    {
        var builder = New();
        for (var i = 0; i < 6; i++)
            builder.P($"line {i}");

        Assert.True(Check(builder.Build(), limits: new OfficeLimits(MaxParagraphs: 6)).Ok);
        builder.P("one more");
        AssertRefused(Check(builder.Build(), limits: new OfficeLimits(MaxParagraphs: 6)), "too_large");
    }

    [Fact]
    public void APackageThatExpandsTooFar_IsRefused()
    {
        AssertRefused(Check(Clean(), limits: new OfficeLimits(MaxUncompressedBytes: 200)), "expands_too_far");
    }

    [Fact]
    public void TooManyParts_IsRefused()
    {
        AssertRefused(Check(Clean(), limits: new OfficeLimits(MaxZipEntries: 2)), "too_many_parts");
    }

    [Fact]
    public void ADtdInAContentPart_IsRefusedAsDamaged()
    {
        const string hostile = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY a \"aaaa\">]>" +
                               "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body/></w:document>";

        AssertRefused(Check(XlsxFixtures.WithEntry(Clean(), "word/document.xml", hostile)), "not_a_document");
    }
}
