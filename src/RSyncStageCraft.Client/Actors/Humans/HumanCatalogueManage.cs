namespace RSyncStageCraft.Core.Actors.Humans;

// The saved looks' local management steps (rename and a
// confirmed delete) and the explicit player redraw. Every step is one owner
// press in Appearances; nothing here reaches the server, a publication or a
// placed actor, and nothing is retried.

/// <summary>
/// The step texts. A label holds only ASCII letters, digits,
/// spaces and hyphens (<see cref="HumanCatalogueLabel"/>), so the separator
/// <c> =&gt; </c> cannot be part of one, and a short id is 8 lowercase hex
/// characters. The labels are checked again by the store.
/// </summary>
public static class HumanCatalogueManageCommand
{
    public const string Rename = "rename ";
    public const string RenameSeparator = " => ";
    public const string Delete = "delete-look ";
    public const string Redraw = "redraw-self";

    /// <summary><c>rename &lt;label&gt; =&gt; &lt;new label&gt;</c>.</summary>
    public static bool TryParseRename(string? step, out string label, out string newLabel)
    {
        label = string.Empty;
        newLabel = string.Empty;
        if (step is null || !step.StartsWith(Rename, StringComparison.Ordinal))
            return false;
        var rest = step[Rename.Length..];
        var at = rest.IndexOf(RenameSeparator, StringComparison.Ordinal);
        if (at < 0 || rest.IndexOf(RenameSeparator, at + RenameSeparator.Length, StringComparison.Ordinal) >= 0)
            return false;
        label = rest[..at];
        newLabel = rest[(at + RenameSeparator.Length)..];
        return label.Trim().Length > 0 && newLabel.Trim().Length > 0;
    }

    /// <summary><c>delete-look &lt;short id&gt; &lt;label&gt;</c>.</summary>
    public static bool TryParseDelete(string? step, out string shortId, out string label)
    {
        shortId = string.Empty;
        label = string.Empty;
        if (step is null || !step.StartsWith(Delete, StringComparison.Ordinal))
            return false;
        var rest = step[Delete.Length..];
        if (rest.Length < 10 || rest[8] != ' ' || !rest[..8].All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
            return false;
        shortId = rest[..8];
        label = rest[9..];
        return label.Trim().Length > 0;
    }

    /// <summary>True for any of the three management steps.</summary>
    public static bool IsManageStep(string? step) =>
        step == Redraw || TryParseRename(step, out _, out _) || TryParseDelete(step, out _, out _);

    /// <summary>The delete's result line (counts only).</summary>
    public static string Deleted(string label, string shortId, HumanCatalogueDeleteResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return $"deleted saved look \"{label}\" ({shortId}) from this PC: {result.Removed} stored file(s) removed, {result.Kept} kept for other saved looks, " +
            $"{result.NotRemoved} could not be removed and are counted as unused. Its published copy, if any, and any placed actor are not changed.";
    }

    /// <summary>
    /// A rename's line and how it
    /// is logged. A rename that was made is routine; a refusal stays a problem.
    /// Return the message without its log prefix.
    /// </summary>
    public static (string Line, HumanCatalogueManageLog Log) RenameOutcome(string label, string newLabel, bool renamed, string? refusal)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(newLabel);
        return renamed
            ? ($"renamed saved look \"{label.Trim()}\" to \"{newLabel.Trim()}\" on this PC. Its published copy, My appearances and any placed actor are not changed.",
                HumanCatalogueManageLog.Routine)
            : ($"rename refused: {refusal}.", HumanCatalogueManageLog.Problem);
    }

    /// <summary>
    /// A delete's line and how it is logged. Only a delete that
    /// removed the look and left no file it should have removed is routine. A
    /// delete that left files it could not remove (they are counted as unused)
    /// and a refusal both remain problems. Preserve the diagnostic text.
    /// </summary>
    public static (string Line, HumanCatalogueManageLog Log) DeleteOutcome(string label, string shortId, HumanCatalogueDeleteResult result)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Deleted)
            return ($"delete refused: {result.Refusal}.", HumanCatalogueManageLog.Problem);
        return (Deleted(label.Trim(), shortId, result), result.NotRemoved == 0 ? HumanCatalogueManageLog.Routine : HumanCatalogueManageLog.Problem);
    }
}

/// <summary>The log kind of a rename's or delete's result line (C2: routine is Debug in Release; a problem is a Warning).</summary>
public enum HumanCatalogueManageLog
{
    Routine,
    Problem,
}

/// <summary>
/// Redraw my character. One request per press, on the
/// framework thread: the gates, then the local player re-checked, then
/// exactly one redraw call (Penumbra's, for the player's own object only).
/// Nothing is captured after it, and a refusal or failure is reported, never
/// retried. A convenience, not a fix for a race mismatch.
/// </summary>
public static class HumanPlayerRedraw
{
    public const string Requested =
        "redraw requested for your character (Penumbra). Nothing was captured, and nothing in Glamourer, Penumbra's settings or Customize+ was changed.";

    /// <summary>The line to log: the refusal, the failure, or <see cref="Requested"/>.</summary>
    public static string Request(Func<string?> refusal, Func<ushort?> player, Action<ushort> redraw)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(redraw);
        try
        {
            if (refusal() is { } why)
                return $"redraw refused: {why}. Nothing was redrawn.";
            if (player() is not { } index)
                return "redraw refused: your character was not found. Nothing was redrawn.";
            redraw(index);
            return Requested;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The type only: a provider message may name a path.
            return $"redraw failed ({exception.GetType().Name}); it is not retried.";
        }
    }
}
