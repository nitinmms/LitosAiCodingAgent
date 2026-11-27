using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Litos.Gui.Buzzies.Learning;
using Litos.Office;

namespace Litos.Gui.Buzzies.Routines;

/// <summary>
/// Where a routine's input comes from (design §3 RoutineInputSpec): a folder the user chose, a file
/// pattern, and whether files it has already processed should be skipped. <see cref="Pattern"/> is a
/// plain <c>*</c>/<c>?</c> glob relative to the folder, so "*.xlsx" and "Sales *.xlsx" both work.
/// </summary>
public sealed record RoutineInputSpec(string? Folder, string? Pattern, bool OnlyUnprocessed)
{
    public const string DefaultPattern = "*.xlsx";

    /// <summary>The glob to use, defaulting to every .xlsx when none was given.</summary>
    public string EffectivePattern => string.IsNullOrWhiteSpace(Pattern) ? DefaultPattern : Pattern.Trim();
}

public enum InputSelectionKind { None, One, Ambiguous, Error }

/// <summary>The one file a run will read, or why there isn't exactly one.</summary>
public sealed record InputSelection(InputSelectionKind Kind, string? Path, string? Sha256, byte[]? Bytes,
    IReadOnlyList<string> Names, string? Error)
{
    public static InputSelection None { get; } = new(InputSelectionKind.None, null, null, null, [], null);

    public static InputSelection One(string path, string sha, byte[] bytes) =>
        new(InputSelectionKind.One, path, sha, bytes, [], null);

    public static InputSelection Ambiguous(IReadOnlyList<string> names) =>
        new(InputSelectionKind.Ambiguous, null, null, null, names, null);

    public static InputSelection Failed(string error) =>
        new(InputSelectionKind.Error, null, null, null, [], error);

    public LoadedInput AsLoadedInput() => Kind == InputSelectionKind.One
        ? new LoadedInput(System.IO.Path.GetFileName(Path!), Bytes!, Sha256!)
        : throw new InvalidOperationException("This selection has no single file.");
}

/// <summary>
/// Picks the one file a routine should read from its watched folder (design §3 RoutineInputSelector).
/// Pure apart from listing and hashing, so the rules are fully testable. It looks only at the folder
/// itself (never below it) and only at files the user would recognise as inputs: never Excel's lock
/// files, dotfiles, hidden or link files, anything that isn't .xlsx, anything empty, or anything over
/// the size limit. More than one candidate is always <see cref="InputSelectionKind.Ambiguous"/> — the
/// newest is not assumed to be the right one, because a wrong guess would quietly report the wrong month.
/// </summary>
public static class RoutineInputSelector
{
    public static InputSelection Select(string? folder, RoutineInputSpec spec, Func<string, bool> isProcessed,
        OfficeLimits? limits = null)
    {
        limits ??= OfficeLimits.Default;
        if (string.IsNullOrWhiteSpace(folder))
            return InputSelection.Failed("No input folder is set for this routine.");

        DirectoryInfo directory;
        try
        {
            directory = new DirectoryInfo(folder);
            if (!directory.Exists)
                return InputSelection.Failed($"The input folder '{folder}' doesn't exist any more.");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return InputSelection.Failed($"The input folder '{folder}' isn't a usable path.");
        }

        var matcher = Glob(spec.EffectivePattern);
        List<FileInfo> candidates;
        try
        {
            candidates = [.. directory.EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(f => IsCandidate(f, matcher, limits))
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return InputSelection.Failed($"The input folder '{folder}' couldn't be read: {ex.Message}");
        }

        // Only-unprocessed needs each candidate's hash to ask whether it was handled before; with the
        // switch off nothing is read until one file has been chosen, so a big folder costs nothing.
        var unprocessed = new List<FileInfo>();
        foreach (var file in candidates)
        {
            if (!spec.OnlyUnprocessed)
            {
                unprocessed.Add(file);
                continue;
            }

            string sha;
            try
            {
                sha = Hash(file, limits);
            }
            catch (OfficeFileException ex)
            {
                return InputSelection.Failed(ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return InputSelection.Failed($"'{file.Name}' in '{folder}' couldn't be read: {ex.Message}");
            }
            if (!isProcessed(sha))
                unprocessed.Add(file);
        }

        if (unprocessed.Count == 0)
            return InputSelection.None;
        if (unprocessed.Count > 1)
            return InputSelection.Ambiguous([.. unprocessed.Select(f => f.Name)]);

        var chosen = unprocessed[0];
        try
        {
            var loaded = LoadedInput.FromPath(chosen.FullName, limits);
            return InputSelection.One(chosen.FullName, loaded.Sha256, loaded.Bytes);
        }
        catch (OfficeFileException ex)
        {
            return InputSelection.Failed(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return InputSelection.Failed($"'{chosen.Name}' in '{folder}' couldn't be read: {ex.Message}");
        }
    }

    /// <summary>The file's SHA-256, streamed so a large candidate is never held in memory whole.</summary>
    private static string Hash(FileInfo file, OfficeLimits limits)
    {
        using var stream = LoadedInput.OpenShared(file.FullName);
        if (stream.Length > limits.MaxFileBytes)
            throw new IOException($"it is larger than the {limits.MaxFileBytes / (1024 * 1024)} MB limit");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            hash.AppendData(buffer, 0, read);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Whether a file the folder lists is one the routine should consider at all.</summary>
    private static bool IsCandidate(FileInfo file, Func<string, bool> matcher, OfficeLimits limits)
    {
        if (file.Name.StartsWith("~$", StringComparison.Ordinal) || file.Name.StartsWith('.'))
            return false;
        if (file.Attributes.HasFlag(FileAttributes.Hidden) || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return false;
        if (!Path.GetExtension(file.Name).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            return false;
        if (file.Length <= 0 || file.Length > limits.MaxFileBytes)
            return false;
        return matcher(file.Name);
    }

    /// <summary>Case-insensitive <c>*</c>/<c>?</c> glob over a file name, so "sales *.xlsx" matches
    /// "Sales Dec.xlsx" on every OS.</summary>
    public static Func<string, bool> Glob(string pattern)
    {
        var text = string.IsNullOrWhiteSpace(pattern) ? RoutineInputSpec.DefaultPattern : pattern.Trim();
        var regex = new StringBuilder("^");
        foreach (var ch in text)
            regex.Append(ch switch
            {
                '*' => ".*",
                '?' => ".",
                _ => Regex.Escape(ch.ToString()),
            });
        regex.Append('$');
        var compiled = new Regex(regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return name => compiled.IsMatch(name);
    }
}
