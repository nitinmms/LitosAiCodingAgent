using static Litos.Office.PackageChecks;

namespace Litos.Office.Excel;

/// <summary>
/// The check every workbook passes before ClosedXML parses it (spec §11): only plain .xlsx, no
/// macros, no encryption, no external links or embedded objects, and no ZIP that expands far
/// beyond its size. It reads the package with <see cref="ZipArchive"/> only, never extracts to
/// disk, and reads XML with DTDs prohibited, so a hostile file is refused before it can cost
/// anything. Every refusal is a sentence naming the file and what to do.
/// </summary>
public static class WorkbookGate
{
    public static GateResult Check(byte[] bytes, string fileName, OfficeLimits? limits = null)
    {
        limits ??= OfficeLimits.Default;
        var findings = new List<Finding>();
        var name = Path.GetFileName(fileName);

        if (!string.Equals(Path.GetExtension(fileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            return Refuse(findings, "not_xlsx",
                $"{name} isn't an .xlsx workbook. Litos only reads Excel .xlsx files (not .xlsm, .xls or .csv) for now.");

        if (bytes.LongLength > limits.MaxFileBytes)
            return Refuse(findings, "too_large",
                $"{name} is {bytes.LongLength / (1024 * 1024)} MB, over the {limits.MaxFileBytes / (1024 * 1024)} MB limit for a workbook Litos learns from or runs on.");

        if (IsOleCompound(bytes))
            return Refuse(findings, "encrypted_or_legacy",
                $"{name} is password-protected or saved in the old Excel format. Open it in Excel, remove the password, and save it as a normal .xlsx.");

        var zip = TryOpen(bytes);
        if (zip is null)
            return Refuse(findings, "not_a_workbook", $"{name} isn't a valid Excel workbook (the file may be damaged).");

        using (zip)
        {
            switch (ExpansionProblem(zip, limits))
            {
                case "too_many_parts":
                    return Refuse(findings, "too_many_parts", $"{name} has an unusually large number of internal parts, so Litos won't open it.");
                case { } code:
                    return Refuse(findings, code, $"{name} expands to far more data than its size suggests, so Litos won't open it.");
            }

            var hasWorkbook = false;
            foreach (var entry in zip.Entries)
            {
                var path = PathOf(entry);

                if (path.Equals("xl/workbook.xml", StringComparison.OrdinalIgnoreCase))
                    hasWorkbook = true;
                else if (path.Equals("EncryptedPackage", StringComparison.OrdinalIgnoreCase))
                    return Refuse(findings, "encrypted_or_legacy",
                        $"{name} is password-protected. Open it in Excel, remove the password, and save it again.");
                else if (path.Equals("xl/vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                    return Refuse(findings, "macros", $"{name} contains macros. Litos only reads workbooks without macros; save a copy as a plain .xlsx.");
                else if (path.StartsWith("xl/externalLinks/", StringComparison.OrdinalIgnoreCase))
                    return Refuse(findings, "external_links",
                        $"{name} links to other workbooks. Litos doesn't follow external links; break the links in Excel (Data → Edit Links) and save again.");
                else if (path.StartsWith("xl/embeddings/", StringComparison.OrdinalIgnoreCase)
                         || path.StartsWith("xl/activeX/", StringComparison.OrdinalIgnoreCase)
                         || path.StartsWith("xl/ctrlProps/", StringComparison.OrdinalIgnoreCase))
                    return Refuse(findings, "embedded_objects",
                        $"{name} contains embedded objects or controls, which Litos doesn't open. Save a copy without them.");
            }

            if (!hasWorkbook)
                return Refuse(findings, "not_a_workbook", $"{name} isn't a valid Excel workbook (it has no workbook part).");

            if (zip.GetEntry("[Content_Types].xml") is { } types
                && ReadBounded(types) is { } typesBytes
                && System.Text.Encoding.UTF8.GetString(typesBytes).Contains("macroEnabled", StringComparison.OrdinalIgnoreCase))
                return Refuse(findings, "macros", $"{name} is a macro-enabled workbook. Litos only reads workbooks without macros.");

            foreach (var rels in zip.Entries.Where(e => e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
            {
                var xml = ReadBounded(rels);
                if (xml is null)
                    return Refuse(findings, "not_a_workbook", $"{name} has a damaged internal part, so Litos won't open it.");
                var external = ExternalRelationshipTypes(xml);
                if (external is null)
                    return Refuse(findings, "not_a_workbook", $"{name} has a damaged internal part, so Litos won't open it.");
                if (external.Count > 0)
                    return Refuse(findings, "external_links",
                        $"{name} refers to files or addresses outside the workbook. Litos doesn't follow external links; remove them and save again.");
            }
        }

        return new GateResult(true, findings);
    }
}
