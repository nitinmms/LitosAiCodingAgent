using Litos.Office;
using Litos.Office.Excel;

namespace Litos.Gui.Buzzies.Learning;

/// <summary>
/// A file the user picked, read once into memory and hashed (design §3 LoadedInput, spec §5 step
/// 1: work on copies, keep the originals untouched, record hashes). Everything downstream parses
/// these bytes, so what is hashed is exactly what is used, and the file on disk is never opened for
/// writing. Opened with sharing allowed, so a workbook still open in Excel can be read.
/// </summary>
public sealed record LoadedInput(string FileName, byte[] Bytes, string Sha256)
{
    public static LoadedInput FromPath(string path, OfficeLimits? limits = null)
    {
        limits ??= OfficeLimits.Default;
        var name = Path.GetFileName(path);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > limits.MaxFileBytes)
                throw new OfficeFileException("too_large",
                    $"{name} is {stream.Length / (1024 * 1024)} MB, over the {limits.MaxFileBytes / (1024 * 1024)} MB limit.");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return new LoadedInput(name, bytes, ExcelReader.Sha256Of(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new OfficeFileException("unreadable_file", $"{name} couldn't be opened: {ex.Message}", ex);
        }
    }

    public static LoadedInput FromBytes(string fileName, byte[] bytes) => new(fileName, bytes, ExcelReader.Sha256Of(bytes));
}
