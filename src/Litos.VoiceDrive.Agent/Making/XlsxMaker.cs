using ClosedXML.Excel;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>
/// Writes a spreadsheet with ClosedXML (MIT): each table is a sheet, with a bold frozen header, filters, numbers kept as
/// numbers and "=…" cells as live formulas. Charts go on the sheet of the table before them, as pictures (ClosedXML
/// can't write native charts). Text that isn't in a table goes on a first "Notes" sheet.
/// </summary>
public static class XlsxMaker
{
    public static void Write(DocumentSpec spec, Stream output)
    {
        using var book = new XLWorkbook();
        book.Properties.Title = spec.Title ?? spec.FileName;
        book.Properties.Author = "Litos";

        var notes = spec.Blocks.Where(b => b.Kind is BlockKind.Paragraph or BlockKind.Bullets or BlockKind.Notes).ToList();
        if (notes.Count > 0 || !spec.Blocks.Any(b => b.Kind == BlockKind.Table))
        {
            var sheet = book.Worksheets.Add("Notes");
            var row = 1;
            if (spec.Title is { } title) { sheet.Cell(row, 1).Value = title; sheet.Cell(row, 1).Style.Font.SetBold().Font.SetFontSize(14); row += 2; }
            foreach (var block in spec.Blocks)
                switch (block.Kind)
                {
                    case BlockKind.Heading:
                        sheet.Cell(row, 1).Value = block.Text;
                        sheet.Cell(row++, 1).Style.Font.SetBold();
                        break;
                    case BlockKind.Paragraph or BlockKind.Notes:
                        foreach (var line in block.Text.Split('\n')) sheet.Cell(row++, 1).Value = line;
                        break;
                    case BlockKind.Bullets:
                        for (var i = 0; i < block.Items.Count; i++) sheet.Cell(row++, 1).Value = (block.Numbered ? $"{i + 1}. " : "• ") + block.Items[i];
                        break;
                }
            sheet.Column(1).Width = 100;
            sheet.Column(1).Style.Alignment.WrapText = true;
        }

        IXLWorksheet? last = null;
        string? heading = null;
        var charts = 0;
        foreach (var block in spec.Blocks)
            switch (block.Kind)
            {
                case BlockKind.Heading:
                    heading = block.Text;
                    break;
                case BlockKind.Table:
                    last = Sheet(book, SheetName(book, block.Name ?? heading ?? $"Sheet{book.Worksheets.Count + 1}"), block);
                    heading = null;
                    break;
                case BlockKind.Chart or BlockKind.Image:
                {
                    var sheet = last ?? book.Worksheets.FirstOrDefault(s => s.Name == "Charts") ?? book.Worksheets.Add("Charts");
                    var used = sheet.LastColumnUsed()?.ColumnNumber() ?? 0;
                    var bytes = block.Kind == BlockKind.Chart ? ImageBytes.FromPng(ChartDrawer.Png(block.Chart!, 900, 560), 900, 560) : ImageBytes.Load(block.ImagePath!);
                    using var stream = new MemoryStream(bytes.Data);
                    var picture = sheet.AddPicture(stream).MoveTo(sheet.Cell(2 + 30 * (charts % 4), used + 2));
                    if (bytes.Width > 900) picture.Scale(900.0 / bytes.Width);
                    charts++;
                    break;
                }
            }
        book.SaveAs(output);
    }

    static IXLWorksheet Sheet(XLWorkbook book, string name, DocBlock table)
    {
        var sheet = book.Worksheets.Add(name);
        var row = 1;
        if (table.Columns.Count > 0)
        {
            for (var c = 0; c < table.Columns.Count; c++) sheet.Cell(1, c + 1).Value = table.Columns[c];
            var header = sheet.Range(1, 1, 1, table.Columns.Count);
            header.Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#EEF1F5"));
            sheet.SheetView.FreezeRows(1);
            row = 2;
        }
        foreach (var cells in table.Rows)
        {
            for (var c = 0; c < cells.Count; c++)
            {
                var cell = sheet.Cell(row, c + 1);
                var value = cells[c];
                if (value.Number is { } number) cell.Value = number;
                else if (value.IsFormula) cell.FormulaA1 = value.Text[1..];
                else cell.Value = value.Text;
            }
            row++;
        }
        var width = Math.Max(table.Columns.Count, table.Rows.Select(r => r.Count).DefaultIfEmpty(0).Max());
        if (table.Columns.Count > 0 && table.Rows.Count > 0) sheet.Range(1, 1, row - 1, width).SetAutoFilter();
        // Widths by character count: ClosedXML's AdjustToContents needs system fonts, which a phone may not offer it.
        for (var c = 0; c < width; c++)
        {
            var longest = Math.Max(c < table.Columns.Count ? table.Columns[c].Length + 2 : 0,
                table.Rows.Take(500).Select(r => c < r.Count && !r[c].IsFormula ? r[c].Text.Length : 10).DefaultIfEmpty(0).Max());
            sheet.Column(c + 1).Width = Math.Clamp(longest + 2, 8, 60);
        }
        return sheet;
    }

    /// <summary>A sheet name Excel accepts: no []:*?/\, at most 31 characters, not already used.</summary>
    internal static string SheetName(XLWorkbook book, string wanted)
    {
        var clean = new string([.. wanted.Where(c => "[]:*?/\\".IndexOf(c) < 0)]).Trim('\'', ' ');
        if (clean.Length == 0) clean = "Sheet";
        if (clean.Length > 31) clean = clean[..31];
        var name = clean;
        for (var n = 2; book.Worksheets.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)); n++)
        {
            var suffix = $" ({n})";
            name = (clean.Length + suffix.Length > 31 ? clean[..(31 - suffix.Length)] : clean) + suffix;
        }
        return name;
    }
}
