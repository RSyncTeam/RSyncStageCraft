namespace RSyncStageCraft.Ui;

internal static class AppearanceForm
{
    // Preview common storage refusals before starting capture. The library remains authoritative.
    internal static string? Check(string name, string folder, string notes)
    {
        if (name.Trim().Length > 64) return "Shorten the name to 64 characters.";
        if (Invalid(name.Trim())) return "Choose a name without /, \\, :, # or control characters. Avoid . and ..";
        if (folder.Length > 256) return "Shorten the folder path to 256 characters.";
        if (folder.Length > 0)
        {
            var parts = folder.Split('/');
            if (parts.Length > 8) return "Use at most eight folder levels.";
            if (parts.Any(x => x.Length is 0 or > 64 || x.Trim() != x || Invalid(x)))
                return "Use folder names of 1–64 characters separated by /, for example Town/Shops. Avoid extra spaces, \\, :, #, . and ..";
        }
        if (notes.Length > 512) return "Shorten the notes to 512 characters.";
        return notes.Any(char.IsControl) ? "Remove line breaks or control characters from notes." : null;
    }

    private static bool Invalid(string value) => value is "." or ".." ||
        value.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '#');

    internal static bool TryWarning(string input, out int limit) =>
        int.TryParse(input, out limit) && limit is >= 1 and <= 10000;
}
