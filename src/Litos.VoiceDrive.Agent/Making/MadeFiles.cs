using System.Globalization;
using System.Text;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>A file Litos made on the phone.</summary>
public sealed record MadeFile(string Name, string Path, string What);

/// <summary>
/// Where made files go (docs/ReadMe_VoiceDrive_PhoneFirst.md §4.6): first the app's own folder, then the app hands
/// each to <c>published</c>, which copies it to Downloads/Litos and shows a notification, and says where it went.
/// </summary>
public sealed class MadeFiles(string folder, Func<MadeFile, CancellationToken, Task<string>>? published = null)
{
    public string Folder { get; } = folder;

    /// <summary>A free path in the folder for a file called <paramref name="name"/> with <paramref name="extension"/>.</summary>
    public string NewPath(string name, string extension)
    {
        Directory.CreateDirectory(Folder);
        var clean = CleanName(name);
        var path = System.IO.Path.Combine(Folder, clean + extension);
        for (var n = 2; File.Exists(path); n++) path = System.IO.Path.Combine(Folder, $"{clean} ({n.ToString(CultureInfo.InvariantCulture)}){extension}");
        return path;
    }

    /// <summary>A file name any phone and PC accepts: no path characters, at most 80 characters.</summary>
    public static string CleanName(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var clean = new StringBuilder();
        foreach (var c in name.Trim()) clean.Append(invalid.Contains(c) || char.IsControl(c) ? ' ' : c);
        var text = string.Join(' ', clean.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        if (text.Length > 80) text = text[..80].Trim();
        return text.Length == 0 ? "Litos file" : text;
    }

    /// <summary>Hands a made file to the app; the answer says where the driver will find it.</summary>
    public async Task<string> PublishAsync(MadeFile file, CancellationToken ct)
    {
        if (published is null) return $"It is saved in the app as \"{file.Name}\".";
        try
        {
            return await published(file, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"It is saved in the app as \"{file.Name}\", but couldn't be copied to Downloads ({ex.Message}).";
        }
    }

    /// <summary>The files made so far, newest first.</summary>
    public IReadOnlyList<MadeFile> List() => Directory.Exists(Folder)
        ? [.. new DirectoryInfo(Folder).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).Select(f => new MadeFile(f.Name, f.FullName, ""))]
        : [];

    /// <summary>A made file by its name, with or without the extension.</summary>
    public string? Find(string name)
    {
        var wanted = name.Trim();
        return List().FirstOrDefault(f => string.Equals(f.Name, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(System.IO.Path.GetFileNameWithoutExtension(f.Name), wanted, StringComparison.OrdinalIgnoreCase))?.Path;
    }

    /// <summary>Removes made files older than <paramref name="age"/> (their copies in Downloads stay).</summary>
    public void Clean(TimeSpan age, DateTimeOffset now)
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var file in new DirectoryInfo(Folder).GetFiles())
            if (now - file.LastWriteTimeUtc > age)
                try { file.Delete(); } catch (IOException) { }
    }
}

/// <summary>Turns a <see cref="DocumentSpec"/> into a file of its format.</summary>
public static class DocumentMaker
{
    /// <summary>Writes the document into <paramref name="files"/>' folder; the answer says what was made.</summary>
    public static MadeFile Make(DocumentSpec spec, MadeFiles files)
    {
        var path = files.NewPath(spec.FileName, DocumentSpec.Extension(spec.Format));
        string what;
        try
        {
            using (var stream = File.Create(path))
                what = spec.Format switch
                {
                    DocFormat.Pdf => Pages(PdfMaker.Write(spec, stream), "page"),
                    DocFormat.Docx => Done(() => DocxMaker.Write(spec, stream), "Word document"),
                    DocFormat.Xlsx => Done(() => XlsxMaker.Write(spec, stream), "spreadsheet"),
                    DocFormat.Pptx => Pages(PptxMaker.Write(spec, stream), "slide"),
                    _ => Done(() => PlainText(spec, stream), spec.Format switch { DocFormat.Csv => "CSV file", DocFormat.Markdown => "Markdown file", _ => "text file" }),
                };
        }
        catch
        {
            try { File.Delete(path); } catch (IOException) { }
            throw;
        }
        return new MadeFile(System.IO.Path.GetFileName(path), path, what);
    }

    static string Pages(int count, string unit) => $"{count} {unit}{(count == 1 ? "" : "s")}";

    static string Done(Action write, string what)
    {
        write();
        return what;
    }

    /// <summary>CSV (the first table, or every table one after another), Markdown, or plain text.</summary>
    static void PlainText(DocumentSpec spec, Stream stream)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: spec.Format == DocFormat.Csv));
        if (spec.Format == DocFormat.Csv)
        {
            var tables = spec.Blocks.Where(b => b.Kind == BlockKind.Table).ToList();
            if (tables.Count == 0) throw new MakeProblem("A CSV file needs a table block.");
            foreach (var table in tables)
            {
                if (table.Columns.Count > 0) writer.WriteLine(string.Join(",", table.Columns.Select(Csv)));
                foreach (var row in table.Rows) writer.WriteLine(string.Join(",", row.Select(c => Csv(c.Text))));
            }
            return;
        }
        var md = spec.Format == DocFormat.Markdown;
        if (spec.Title is { } title) writer.WriteLine((md ? "# " : "") + title + "\n");
        foreach (var block in spec.Blocks)
            switch (block.Kind)
            {
                case BlockKind.Heading:
                    writer.WriteLine((md ? new string('#', block.Level + (spec.Title is null ? 0 : 1)) + " " : "") + block.Text + "\n");
                    break;
                case BlockKind.Paragraph or BlockKind.Notes:
                    writer.WriteLine(block.Text + "\n");
                    break;
                case BlockKind.Bullets:
                    for (var i = 0; i < block.Items.Count; i++) writer.WriteLine((block.Numbered ? $"{i + 1}. " : md ? "- " : "• ") + block.Items[i]);
                    writer.WriteLine();
                    break;
                case BlockKind.Table:
                    if (md)
                    {
                        var columns = block.Columns.Count > 0 ? block.Columns : [.. Enumerable.Range(1, block.Rows.Select(r => r.Count).DefaultIfEmpty(1).Max()).Select(i => "")];
                        writer.WriteLine("| " + string.Join(" | ", columns.Select(Md)) + " |");
                        writer.WriteLine("|" + string.Concat(columns.Select(_ => " --- |")));
                        foreach (var row in block.Rows) writer.WriteLine("| " + string.Join(" | ", row.Select(c => Md(c.Text))) + " |");
                    }
                    else
                    {
                        if (block.Columns.Count > 0) writer.WriteLine(string.Join("\t", block.Columns));
                        foreach (var row in block.Rows) writer.WriteLine(string.Join("\t", row.Select(c => c.Text)));
                    }
                    writer.WriteLine();
                    break;
                case BlockKind.Chart:
                    writer.WriteLine($"[Chart: {block.Chart!.Title ?? block.Chart.Kind}]\n");
                    break;
                case BlockKind.Image:
                    writer.WriteLine($"[Picture: {block.Text}]\n");
                    break;
            }
    }

    static string Csv(string text) => text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;

    static string Md(string text) => text.Replace("|", "\\|").Replace("\n", " ");
}
