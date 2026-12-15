using System.Globalization;
using System.Text;

namespace RSyncStageCraft.Core.Appearance;

/// <summary>
/// Appearances UI the lists' name search and My appearances' folder
/// filter. Pure text rules; nothing is read, sent or stored.
/// </summary>
public static class AppearanceListFilter
{
    /// <summary>
    /// True when <paramref name="name"/> contains the trimmed
    /// <paramref name="query"/>, ignoring capitalization; an empty query
    /// matches every name.
    /// </summary>
    public static bool Matches(string? name, string? query)
    {
        var text = query?.Trim() ?? string.Empty;
        return text.Length == 0 || (name ?? string.Empty).Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The distinct non-empty folder names in use, exactly as stored (case
    /// preserved), sorted ignoring capitalization and then exactly.
    /// </summary>
    public static IReadOnlyList<string> Folders(IEnumerable<string?> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        return folders.Where(folder => !string.IsNullOrEmpty(folder)).Select(folder => folder!).Distinct(StringComparer.Ordinal)
            .OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase).ThenBy(folder => folder, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// The folder filter: <see langword="null"/> shows every entry, the empty
    /// string only entries with no folder, and any other value only entries
    /// in exactly that folder (case-sensitive, as stored).
    /// </summary>
    public static bool InFolder(string? entryFolder, string? filter) =>
        filter is null || string.Equals(entryFolder ?? string.Empty, filter, StringComparison.Ordinal);
}

/// <summary>
/// Appearances UI an uploaded entry's folder, as the recorded server
/// baseline (94a766d8) validates it. At most 128 UTF-8 bytes; no Unicode
/// control character (tabs and newlines included); no U+FFFD; no leading or
/// trailing whitespace. The empty string clears the folder. Case is preserved,
/// and a folder is metadata only: nothing on disk is moved. The server checks
/// again and its refusal is shown as it answers.
/// </summary>
public static class AppearanceFolderName
{
    public const int MaximumBytes = 128;

    /// <summary>Null when <paramref name="folder"/> may be sent; otherwise why not.</summary>
    public static string? Refusal(string? folder)
    {
        if (folder is null)
            return "a folder is required (an empty folder clears it)";
        if (folder.Length == 0)
            return null;
        if (char.IsWhiteSpace(folder[0]) || char.IsWhiteSpace(folder[^1]))
            return "a folder cannot start or end with a space";
        var span = folder.AsSpan();
        while (!span.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(span, out var rune, out var used) != System.Buffers.OperationStatus.Done)
                return "a folder cannot hold an invalid character";
            if (rune.Value == 0xFFFD)
                return "a folder cannot hold the replacement character (U+FFFD)";
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Control)
                return "a folder cannot hold a control character, a tab or a line break";
            span = span[used..];
        }
        return Encoding.UTF8.GetByteCount(folder) > MaximumBytes
            ? $"a folder can be at most {MaximumBytes} UTF-8 bytes"
            : null;
    }
}
