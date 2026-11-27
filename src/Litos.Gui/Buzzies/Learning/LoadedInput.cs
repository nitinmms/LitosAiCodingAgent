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
            using var stream = OpenShared(path);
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

    /// <summary>How long to wait before the one retry of a file another program has locked.</summary>
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>Opens a file for reading, allowing others to keep it open (a workbook open in Excel
    /// can be read). A file another program holds exclusively — still being copied in, or saved — is
    /// tried once more after <see cref="LockRetryDelay"/> (design §6), then refused with a sentence
    /// saying it is in use.</summary>
    public static FileStream OpenShared(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (IOException ex) when (IsLocked(ex))
            {
                if (attempt > 0)
                    throw new OfficeFileException("file_in_use",
                        $"{Path.GetFileName(path)} is in use by another program (it may still be copying or saving). Close it or wait a moment, then try again.", ex);
                Thread.Sleep(LockRetryDelay);
            }
        }
    }

    /// <summary>A sharing or lock violation (Windows error 32 or 33). Elsewhere a plain IOException
    /// on opening an existing file for reading is almost always a lock.</summary>
    private static bool IsLocked(IOException ex) => OperatingSystem.IsWindows()
        ? (ex.HResult & 0xFFFF) is 32 or 33
        : ex.GetType() == typeof(IOException);

    public static LoadedInput FromBytes(string fileName, byte[] bytes) => new(fileName, bytes, ExcelReader.Sha256Of(bytes));
}
