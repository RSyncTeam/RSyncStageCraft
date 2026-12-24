using Dalamud.Interface.Utility;

namespace RSyncStageCraft.Ui;

/// <summary>Player-facing labels, availability reasons and confirmation text.</summary>
internal static class UiText
{
    /// <summary>At most this many names in a confirmation, then "and N more".</summary>
    internal const int NameBound = 5;

    internal const string ActorPending = "A change to this actor is waiting for the server. Wait for its result.";
    internal const string NotConnected = "Connect to the RSC server first.";
    internal const string ActorBusy = "Another change (a drag or a save) is in progress. Wait for it to finish.";
    internal const string LooksLoading = "Your human looks are being listed. Wait for the list.";
    internal const string AppearancesUnavailable = "Appearances are not available on this client at this load (see Appearances).";
    internal const string UsedHere = "A human actor here uses this look. Delete that actor first.";
    internal const string AlreadySavedSetting = "This human already uses its saved look's weapon setting.";
    internal const string InvalidName = "Enter a valid name.";
    internal const string SameName = "Type a different name first.";
    internal const string ListingNewRoot = "Listing the saved looks at the new data root...";

    internal const string PlaceNote =
        "Places the chosen look as a human actor two yalms ahead, facing your way. Placing is separate from Upload & Publish.";

    /// <summary>
    /// The affected names, quoted, joined as a sentence fragment
    /// ("A", "B" and "C"), bounded: past <paramref name="bound"/> the rest is
    /// counted ("and 3 more"). Empty for no names.
    /// </summary>
    internal static string Names(IReadOnlyList<string> names, int bound = NameBound)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (bound < 1)
            throw new ArgumentOutOfRangeException(nameof(bound));
        var shown = names.Take(bound).Select(name => "\"" + name + "\"").ToList();
        var rest = names.Count - shown.Count;
        if (shown.Count == 0)
            return string.Empty;
        if (rest > 0)
            return string.Join(", ", shown) + $" and {rest} more";
        return shown.Count == 1 ? shown[0] : string.Join(", ", shown.Take(shown.Count - 1)) + " and " + shown[^1];
    }

    /// <summary>
    /// A list's count line, telling an empty list from a search with
    /// no results: "No saved looks yet. …", "No saved looks match the
    /// search.", or the counts.
    /// </summary>
    internal static string ListLine(string what, int total, int shown, string emptyHint)
    {
        if (total == 0)
            return $"No {what} yet. {emptyHint}".TrimEnd();
        if (shown == 0)
            return $"No {what} match the search.";
        return shown == total ? $"{total} {what}" : $"{shown} of {total} {what}";
    }

    /// <summary>The server lists' state while the connection cannot refresh them (null while it can).</summary>
    internal static string? NotCurrent(string? refusal) =>
        refusal is null ? null : $"These lists are from the last refresh and are not current: {refusal}.";

    /// <summary>Why an actor's row actions are disabled (null when they are not).</summary>
    internal static string? ActorBlock(bool connected, bool canEdit, bool pending) =>
        !connected ? NotConnected : pending ? ActorPending : !canEdit ? ActorBusy : null;

    /// <summary>Why "Load my human looks" is disabled (null when it is not).</summary>
    internal static string? LoadLooksBlock(bool loading, bool appearancesAvailable) =>
        loading ? LooksLoading : !appearancesAvailable ? AppearancesUnavailable : null;

    /// <summary>Why Rename is disabled for a server entry (null when it is not).</summary>
    internal static string? RenameBlock(bool valid, bool unchanged) => !valid ? InvalidName : unchanged ? SameName : null;

    /// <summary>The scope a data-root action works in.</summary>
    internal static string RootScope(string? root) => root is null ? "In the default folder" : $"At the data root {root}";

    /// <summary>Shared looks' delete question: the entry's name and the scope (the server's catalogue only).</summary>
    internal static string DeleteEntryQuestion(string name) =>
        $"Delete \"{name}\" from Shared looks on the server? Saved looks on this PC are not changed.";

    /// <summary>"Remove these saved looks" (a STOP's way out): how many, which, and where.</summary>
    internal static string RemoveLooksQuestion(IReadOnlyList<string> labels) =>
        $"Removes {labels.Count} saved look(s) from this PC: {Names(labels)}. Files another saved look uses are kept; " +
        "published copies and placed actors are not changed.";

    /// <summary>A fixed width given at 100 % UI scale, scaled to the current one so fields and lists fit at 150 % and 200 %.</summary>
    internal static float Scaled(float pixels) => pixels * ImGuiHelpers.GlobalScale;

    // Keep the event type and outcome intact in the diagnostic history. Only the
    // player-facing copy omits the internal subsystem identifier.
    internal static string LookMessage(string text)
    {
        if (text.StartsWith(HumanSharedActorRun.LogPrefix, StringComparison.Ordinal))
            text = text[HumanSharedActorRun.LogPrefix.Length..];
        else if (text.StartsWith(HumanCatalogueRun.LogPrefix, StringComparison.Ordinal))
            text = text[HumanCatalogueRun.LogPrefix.Length..];

        const string upload = "upload refused: ";
        const string capture = "capture refused: ";
        if (text.StartsWith(upload, StringComparison.Ordinal))
            return "Could not upload the look. " + Capitalize(text[upload.Length..]);
        if (text.StartsWith(capture, StringComparison.Ordinal))
            return "Could not save the look. " + Capitalize(text[capture.Length..]);
        return Capitalize(text);
    }

    private static string Capitalize(string text) =>
        text.Length == 0 || !char.IsLower(text[0]) ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
