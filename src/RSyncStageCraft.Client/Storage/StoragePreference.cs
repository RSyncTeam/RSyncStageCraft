using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RSyncStageCraft.Core.Storage;

/// <summary>The "Compress RSC files" value the preference authority holds.</summary>
public enum StorageCompressionValue
{
    Unset,
    On,
    Off,
}

public enum StoragePreferenceOrigin
{
    /// <summary>Unset became On at a first use with nothing saved before (compression on by default).</summary>
    Adopted,

    /// <summary>The owner's own choice (the checkbox, or "Decompress stored files", which turns it off first).</summary>
    Explicit,

    /// <summary>Taken once from the saved configuration's <c>CompressNewFiles</c> (<c>true</c> or <c>false</c>).</summary>
    Migrated,
}

public enum StoragePreferenceRepair
{
    /// <summary>Nothing: the preference is available.</summary>
    None,

    /// <summary>Choosing On or Off replaces it (recovery, or a new authority).</summary>
    Choose,

    /// <summary>Not set up yet, or another game process holds the records: choosing On or Off also sets it up.</summary>
    Wait,

    /// <summary>A link, a folder or a file too large to keep a copy of: choosing On or Off cannot repair it; it is fixed by hand.</summary>
    ByHand,
}

/// <summary>A request token. A change is applied only while the authority still reads exactly this.</summary>
public readonly record struct StoragePreferenceToken(string AuthorityId, long Revision, StorageCompressionValue Value);

/// <summary>
/// What a reader concluded. Either <see cref="Available"/>
/// with its <see cref="Token"/>, or unavailable with its <see cref="Reason"/>
/// (a sentence fragment that names no path) and what repairs it.
/// </summary>
public sealed record StoragePreferenceState(StoragePreferenceToken? Token, StoragePreferenceOrigin Origin, string? Reason, StoragePreferenceRepair Repair)
{
    public bool Available => Token is not null;

    /// <summary>True only for an available On. Unset and every unavailable state request no compression.</summary>
    public bool On => Token?.Value == StorageCompressionValue.On;

    internal static StoragePreferenceState Of(StoragePreferenceToken token, StoragePreferenceOrigin origin) =>
        new(token, origin, null, StoragePreferenceRepair.None);

    internal static StoragePreferenceState Unavailable(string reason, StoragePreferenceRepair repair) =>
        new(null, StoragePreferenceOrigin.Explicit, reason, repair);
}

/// <summary>
/// <c>compression-preference.json</c> in the settings folder, the
/// only authority once it exists. Enumerations are kept as exact strings, so
/// a number or another spelling is unreadable (never coerced).
/// </summary>
public sealed record StorageCompressionPreferenceRecord(string Format, string Value, long Revision, string Origin, string AuthorityId)
{
    public const string CurrentFormat = "rsc-compression-preference-1";
}

/// <summary>
/// <c>compression-preference-receipt.json</c>, the
/// authority's publication history. The compression state record is not
/// changed (older builds read it with unknown members refused).
/// </summary>
/// <remarks>
/// the two names may be null but never absent (the writer always
/// writes both), so a receipt missing either key is unreadable.
/// </remarks>
public sealed record StorageCompressionPreferenceReceipt(string Format, string AuthorityId, string State, string Origin,
    [property: JsonRequired] string? TemporaryName, [property: JsonRequired] string? PreservedName)
{
    public const string CurrentFormat = "rsc-compression-preference-receipt-1";
    public const string Publishing = "Publishing";
    public const string Published = "Published";
    public const string FirstUse = "FirstUse";
    public const string Recovery = "Recovery";
}

/// <summary>The saved configuration's <c>CompressNewFiles</c>, read once as the migration input.</summary>
public enum StorageMigrationInput
{
    /// <summary>No file, or the property missing or null.</summary>
    Unset,
    On,
    Off,

    /// <summary>Any other value, or a file that could not be read: no record is written.</summary>
    Unreadable,
}

public enum StoragePreferenceStep
{
    Applied,

    /// <summary>The authority no longer reads the step's token: nothing was changed, and this is never reported as applied.</summary>
    Superseded,

    /// <summary>The record lock was held elsewhere: retried.</summary>
    Busy,
}

public enum StoragePreferenceCommitKind
{
    Committed,
    Busy,
    Refused,
}

/// <summary>An explicit choice's commit. <see cref="State"/> is the new authority when committed.</summary>
public sealed record StoragePreferenceCommit(StoragePreferenceCommitKind Kind, StoragePreferenceState? State, string? Refusal,
    StoragePreferenceRepair Repair = StoragePreferenceRepair.None);

/// <summary>
/// The
/// preference authority, its receipt, first use, recovery and the token check.
/// Every write is made under the storage record lock (<c>storage-compression.lock</c>),
/// taken once by the public entry points and never again inside them; the
/// token check (<see cref="IsCurrent"/>) takes no lock, so a step that already
/// holds it can call it. Reads are bounded (4 KiB) and strict. Every failed
/// read or listing means unavailable, never "absent".
/// </summary>
public static class StoragePreferences
{
    public const string AuthorityFile = "compression-preference.json";
    public const string ReceiptFile = "compression-preference-receipt.json";

    /// <summary>The authority's publication temporary: <c>compression-preference.json.new-&lt;12 hex&gt;</c>.</summary>
    public const string TemporaryPrefix = AuthorityFile + ".new-";

    /// <summary>A preserved unreadable authority: <c>compression-preference.unreadable-&lt;yyyyMMddTHHmmssZ&gt;-&lt;12 hex&gt;.json</c>. Never removed by RSC.</summary>
    public const string PreservedPrefix = "compression-preference.unreadable-";

    public const int MaximumBytes = 4096;

    /// <summary>The largest unreadable authority that is preserved by copying; a larger one is left for the owner to move aside.</summary>
    public const long MaximumPreservedBytes = 64L * 1024 * 1024;

    public const long MaximumRevision = 1_000_000_000_000L;

    public const string UnreadableReason = "the compression setting could not be read";
    public const string NotAFileReason = "the compression setting's file or its receipt is a link, a folder or not a plain file";
    public const string MismatchReason = "the compression setting's receipt is missing, unreadable or names another setting";
    public const string MissingReason = "the compression setting is missing although one was saved before";
    public const string LeftoverReason = "files of an earlier compression setting were found, but no setting";
    public const string ListingReason = "the settings folder could not be listed";
    public const string ConfigurationReason = "the saved configuration's compression setting could not be read";
    public const string NotSetUpReason = "the compression setting is not set up yet";
    public const string BusyReason = "the compression setting is being changed by another load or game process";
    public const string WriteReason = "the compression setting could not be saved";
    public const string TooLargeReason =
        "the unreadable compression setting is too large for RSC to keep a copy of; move " + AuthorityFile + " out of the plugin's settings folder by hand";
    public const string PreserveReason = "a copy of the unreadable compression setting could not be made and checked; nothing was replaced";

    /// <summary>At most this many preserved copies are made; past it a new one is refused.</summary>
    public const int MaximumPreservedCopies = 8;

    public const string CopiesReason =
        "RSC already keeps 8 copies of unreadable compression settings and makes no more; move the " + PreservedPrefix +
        "… files out of the plugin's settings folder by hand";

    private static readonly Regex TemporaryGrammar = new(@"\Acompression-preference\.json\.new-[0-9a-f]{12}\z", RegexOptions.CultureInvariant);

    private static readonly Regex PreservedGrammar =
        new(@"\Acompression-preference\.unreadable-[0-9]{8}T[0-9]{6}Z-[0-9a-f]{12}\.json\z", RegexOptions.CultureInvariant);

    public static string AuthorityPath(StorageLayout layout) => Path.Combine(layout.ConfigDirectory, AuthorityFile);

    public static string ReceiptPath(StorageLayout layout) => Path.Combine(layout.ConfigDirectory, ReceiptFile);

    /// <summary>
    /// Accept a single leaf name matching the compression preference
    /// temporary grammar; no separator, no absolute or parent path, and never
    /// the authority, the receipt or the configuration file.
    /// </summary>
    public static bool IsTemporaryName(string? name) => name is not null && TemporaryGrammar.IsMatch(name) && IsLeaf(name);

    /// <summary>As <see cref="IsTemporaryName"/>, for a preserved copy's name.</summary>
    public static bool IsPreservedName(string? name) => name is not null && PreservedGrammar.IsMatch(name) && IsLeaf(name);

    private static bool IsLeaf(string name) =>
        name.Length is > 0 and < 128 && name.IndexOfAny(['/', '\\', ':', '\0']) < 0 && !Path.IsPathRooted(name) &&
        string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal) && name is not ("." or "..") &&
        !string.Equals(name, AuthorityFile, StringComparison.OrdinalIgnoreCase) && !string.Equals(name, ReceiptFile, StringComparison.OrdinalIgnoreCase) &&
        !name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("RSyncStageCraft", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The preference as it stands, read only (the worker's admission check,
    /// a peer's cache, the Storage section). No lock, no write, no clean-up.
    /// </summary>
    public static StoragePreferenceState Current(StorageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var authority = ReadAuthority(layout, out var authorityShape);
        var receipt = ReadReceipt(layout, out var receiptShape);
        return Decide(layout, authorityShape, authority, receiptShape, receipt, out _);
    }

    /// <summary>
    /// Current only when the authority is available and its
    /// id, revision and value all equal <paramref name="token"/>; an absent,
    /// unreadable or replaced authority is never Current. Takes no lock: a
    /// step that holds the record lock calls it after taking it.
    /// </summary>
    public static bool IsCurrent(StorageLayout layout, StoragePreferenceToken token) => Current(layout).Token is { } now && now == token;

    /// <summary>
    /// Resolve the saved preference under the record lock. A
    /// Publishing receipt's own temporary file is removed, a matching
    /// Publishing receipt is completed, an available Unset is adopted (a
    /// compare-and-set), and first use migrates or adopts. Nothing is decided
    /// when the lock is held elsewhere. <paramref name="published"/> is true
    /// when this call published or committed a value (it is then applied).
    /// </summary>
    public static StoragePreferenceState Load(StorageLayout layout, IStorageLocks locks, Func<StorageMigrationInput> migration, out bool published,
        Action<string>? checkpoint = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(locks);
        ArgumentNullException.ThrowIfNull(migration);
        published = false;
        using var hold = locks.TryRecord();
        if (hold is null)
            return StoragePreferenceState.Unavailable(BusyReason, StoragePreferenceRepair.Wait);
        try
        {
            var authority = ReadAuthority(layout, out var authorityShape);
            var receipt = ReadReceipt(layout, out var receiptShape);
            var removed = receipt is not { State: StorageCompressionPreferenceReceipt.Publishing } || RemoveOwnedTemporary(layout, receipt);
            var state = Decide(layout, authorityShape, authority, receiptShape, receipt, out var firstUse);
            if (state.Token is { } token)
            {
                if (receipt!.State == StorageCompressionPreferenceReceipt.Publishing && removed)
                    TryComplete(layout, receipt, checkpoint);
                if (token.Value != StorageCompressionValue.Unset)
                    return state;
                // Adoption is one compare-and-set: Unset still on disk, under the lock, becomes On.
                published = true;
                return CommitLocked(layout, authority!, StorageCompressionValue.On, StoragePreferenceOrigin.Adopted, checkpoint);
            }
            if (!firstUse)
                return state;
            if (!removed)
                return StoragePreferenceState.Unavailable(LeftoverReason, StoragePreferenceRepair.Choose);
            StorageMigrationInput input;
            try
            {
                input = migration();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                input = StorageMigrationInput.Unreadable;
            }
            if (input == StorageMigrationInput.Unreadable)
                return StoragePreferenceState.Unavailable(ConfigurationReason, StoragePreferenceRepair.Choose);
            published = true;
            return input switch
            {
                StorageMigrationInput.On => PublishFirstUse(layout, StorageCompressionValue.On, StoragePreferenceOrigin.Migrated, checkpoint),
                StorageMigrationInput.Off => PublishFirstUse(layout, StorageCompressionValue.Off, StoragePreferenceOrigin.Migrated, checkpoint),
                _ => PublishFirstUse(layout, StorageCompressionValue.On, StoragePreferenceOrigin.Adopted, checkpoint),
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            published = false;
            return StoragePreferenceState.Unavailable(WriteReason, StoragePreferenceRepair.Choose);
        }
    }

    /// <summary>
    /// The owner's explicit choice, under the
    /// record lock. An available authority gets the next revision (same id).
    /// Otherwise a new authority is published: by recovery (the existing
    /// file's bytes preserved first), as a first use when that is allowed,
    /// or as a new authority with no bytes to preserve. A link, a folder or a
    /// file too large to copy is refused; the owner fixes it by hand.
    /// </summary>
    public static StoragePreferenceCommit Choose(StorageLayout layout, IStorageLocks locks, bool on, Action<string>? checkpoint = null,
        Func<DateTime>? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(locks);
        var value = on ? StorageCompressionValue.On : StorageCompressionValue.Off;
        using var hold = locks.TryRecord();
        if (hold is null)
            return new(StoragePreferenceCommitKind.Busy, null, BusyReason, StoragePreferenceRepair.Wait);
        try
        {
            var authority = ReadAuthority(layout, out var authorityShape);
            var receipt = ReadReceipt(layout, out var receiptShape);
            var removed = receipt is not { State: StorageCompressionPreferenceReceipt.Publishing } || RemoveOwnedTemporary(layout, receipt);
            var state = Decide(layout, authorityShape, authority, receiptShape, receipt, out var firstUse);
            if (state.Available)
            {
                if (receipt!.State == StorageCompressionPreferenceReceipt.Publishing && removed)
                    TryComplete(layout, receipt, checkpoint);
                return Committed(CommitLocked(layout, authority!, value, StoragePreferenceOrigin.Explicit, checkpoint));
            }
            if (state.Repair == StoragePreferenceRepair.ByHand)
                return new(StoragePreferenceCommitKind.Refused, null, state.Reason, StoragePreferenceRepair.ByHand);
            if (authorityShape == Shape.Unknown || receiptShape == Shape.Unknown)
                return new(StoragePreferenceCommitKind.Refused, null, UnreadableReason, StoragePreferenceRepair.Choose);
            if (authorityShape == Shape.File)
                return Recover(layout, value, preserve: true, checkpoint, utcNow ?? (() => DateTime.UtcNow));
            // No authority: a first use only where a load could also have made one; otherwise a new authority (nothing to preserve).
            if (firstUse && removed)
                return Committed(PublishFirstUse(layout, value, StoragePreferenceOrigin.Explicit, checkpoint));
            return Recover(layout, value, preserve: false, checkpoint, utcNow ?? (() => DateTime.UtcNow));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(StoragePreferenceCommitKind.Refused, null, WriteReason, StoragePreferenceRepair.Choose);
        }
    }

    private static StoragePreferenceCommit Committed(StoragePreferenceState state) => new(StoragePreferenceCommitKind.Committed, state, null);

    internal enum Shape
    {
        Absent,
        File,

        /// <summary>A link, a folder or anything but a plain file: never followed, moved or deleted.</summary>
        Other,

        /// <summary>Its shape could not be checked.</summary>
        Unknown,
    }

    internal static Shape ShapeOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
                return StorageFiles.IsLink(info) || (info.Attributes & FileAttributes.Device) != 0 ? Shape.Other : Shape.File;
            // A link is never followed: FileInfo sees the link itself (a dangling one too, on Windows), so a link to a folder lands here.
            if (Directory.Exists(path))
                return Shape.Other;
            return Shape.Absent;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return Shape.Unknown;
        }
    }

    private static StorageCompressionPreferenceRecord? ReadAuthority(StorageLayout layout, out Shape shape)
    {
        var path = AuthorityPath(layout);
        shape = ShapeOf(path);
        if (shape != Shape.File)
            return null;
        return StorageFiles.Read(path, out StorageCompressionPreferenceRecord? record, MaximumBytes) == StorageReadStatus.Read && Valid(record!)
            ? record
            : null;
    }

    private static StorageCompressionPreferenceReceipt? ReadReceipt(StorageLayout layout, out Shape shape)
    {
        var path = ReceiptPath(layout);
        shape = ShapeOf(path);
        if (shape != Shape.File)
            return null;
        return StorageFiles.Read(path, out StorageCompressionPreferenceReceipt? receipt, MaximumBytes) == StorageReadStatus.Read && Valid(receipt!)
            ? receipt
            : null;
    }

    internal static bool Valid(StorageCompressionPreferenceRecord record) =>
        record.Format == StorageCompressionPreferenceRecord.CurrentFormat && ValueOf(record.Value) is not null && OriginOf(record.Origin) is not null &&
        record.Revision is >= 1 and <= MaximumRevision && StorageFiles.IsId(record.AuthorityId);

    internal static bool Valid(StorageCompressionPreferenceReceipt receipt) =>
        receipt.Format == StorageCompressionPreferenceReceipt.CurrentFormat && StorageFiles.IsId(receipt.AuthorityId) &&
        receipt.State is StorageCompressionPreferenceReceipt.Publishing or StorageCompressionPreferenceReceipt.Published &&
        receipt.Origin is StorageCompressionPreferenceReceipt.FirstUse or StorageCompressionPreferenceReceipt.Recovery &&
        (receipt.TemporaryName is null || IsTemporaryName(receipt.TemporaryName)) &&
        (receipt.PreservedName is null || IsPreservedName(receipt.PreservedName)) &&
        // A Publishing receipt always names its temporary file; a Published one never does. Only a recovery preserves bytes.
        (receipt.State == StorageCompressionPreferenceReceipt.Publishing) == (receipt.TemporaryName is not null) &&
        (receipt.Origin == StorageCompressionPreferenceReceipt.Recovery || receipt.PreservedName is null);

    private static StorageCompressionValue? ValueOf(string? text) => text switch
    {
        "Unset" => StorageCompressionValue.Unset,
        "On" => StorageCompressionValue.On,
        "Off" => StorageCompressionValue.Off,
        _ => null,
    };

    private static StoragePreferenceOrigin? OriginOf(string? text) => text switch
    {
        "Adopted" => StoragePreferenceOrigin.Adopted,
        "Explicit" => StoragePreferenceOrigin.Explicit,
        "Migrated" => StoragePreferenceOrigin.Migrated,
        _ => null,
    };

    private static StoragePreferenceToken TokenOf(StorageCompressionPreferenceRecord record) =>
        new(record.AuthorityId, record.Revision, ValueOf(record.Value)!.Value);

    /// <summary>
    /// The correction's load table, read only. <paramref name="firstUse"/> is
    /// true where first use may run (a <c>Publishing</c> <c>FirstUse</c>
    /// receipt, or no receipt in a folder listed clean); the caller still
    /// removes that receipt's own temporary file first.
    /// </summary>
    private static StoragePreferenceState Decide(StorageLayout layout, Shape authorityShape, StorageCompressionPreferenceRecord? authority,
        Shape receiptShape, StorageCompressionPreferenceReceipt? receipt, out bool firstUse)
    {
        firstUse = false;
        if (authorityShape == Shape.Other || receiptShape == Shape.Other)
            return StoragePreferenceState.Unavailable(NotAFileReason, StoragePreferenceRepair.ByHand);
        if (authorityShape == Shape.Unknown || receiptShape == Shape.Unknown)
            return StoragePreferenceState.Unavailable(UnreadableReason, StoragePreferenceRepair.Choose);
        if (authorityShape == Shape.File)
        {
            if (authority is null)
                return StoragePreferenceState.Unavailable(UnreadableReason, StoragePreferenceRepair.Choose);
            // A readable authority with no receipt, an unreadable one, or one about another authority (implementation note 1).
            if (receipt is null || !string.Equals(receipt.AuthorityId, authority.AuthorityId, StringComparison.Ordinal))
                return StoragePreferenceState.Unavailable(MismatchReason, StoragePreferenceRepair.Choose);
            return StoragePreferenceState.Of(TokenOf(authority), OriginOf(authority.Origin)!.Value);
        }
        string? own = null;
        if (receiptShape == Shape.File)
        {
            // A receipt never authorizes migration on its own: only a Publishing FirstUse one, whose authority was never published.
            if (receipt is not { State: StorageCompressionPreferenceReceipt.Publishing, Origin: StorageCompressionPreferenceReceipt.FirstUse })
                return StoragePreferenceState.Unavailable(MissingReason, StoragePreferenceRepair.Choose);
            own = receipt.TemporaryName;
        }
        // The orphan test, applied to both first-use cases (implementation note 1): any other temporary or preserved file means
        // an authority may have existed.
        switch (HasLeftovers(layout, own))
        {
            case null:
                return StoragePreferenceState.Unavailable(ListingReason, StoragePreferenceRepair.Choose);
            case true:
                return StoragePreferenceState.Unavailable(LeftoverReason, StoragePreferenceRepair.Choose);
        }
        firstUse = true;
        return StoragePreferenceState.Unavailable(NotSetUpReason, StoragePreferenceRepair.Wait);
    }

    /// <summary>
    /// True when the settings folder holds a temporary or preserved file of
    /// C4's (other than <paramref name="except"/>); null when it could not be
    /// listed (never "none").
    /// </summary>
    private static bool? HasLeftovers(StorageLayout layout, string? except)
    {
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(layout.ConfigDirectory, "compression-preference*"))
            {
                var name = Path.GetFileName(path);
                if (except is not null && string.Equals(name, except, StringComparison.Ordinal))
                    continue;
                if (name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase) || name.StartsWith(PreservedPrefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes only the exact temporary file
    /// a <c>Publishing</c> receipt names, after validating its name, keeping
    /// it inside the settings folder, and only when it is a plain file (a
    /// link or a folder there is never followed or removed). True when it is
    /// gone (or never existed).
    /// </summary>
    private static bool RemoveOwnedTemporary(StorageLayout layout, StorageCompressionPreferenceReceipt receipt)
    {
        if (receipt.State != StorageCompressionPreferenceReceipt.Publishing || !IsTemporaryName(receipt.TemporaryName))
            return false;
        var path = Path.GetFullPath(Path.Combine(layout.ConfigDirectory, receipt.TemporaryName!));
        if (!string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(layout.ConfigDirectory), StringComparison.OrdinalIgnoreCase))
            return false;
        switch (ShapeOf(path))
        {
            case Shape.Absent:
                return true;
            case Shape.File:
                try
                {
                    File.Delete(path);
                    return ShapeOf(path) == Shape.Absent;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            default:
                return false;
        }
    }

    /// <summary>An ordinary commit: the same authority id, the next revision. The caller holds the lock and read <paramref name="current"/> under it.</summary>
    private static StoragePreferenceState CommitLocked(StorageLayout layout, StorageCompressionPreferenceRecord current, StorageCompressionValue value,
        StoragePreferenceOrigin origin, Action<string>? checkpoint)
    {
        if (current.Revision >= MaximumRevision)
            throw new IOException("The compression setting's revision is at its bound.");
        var next = current with { Value = value.ToString(), Revision = current.Revision + 1, Origin = origin.ToString() };
        WriteVerified(layout, AuthorityPath(layout), next, AuthorityFile + "." + StorageFiles.NewId() + ".tmp", overwrite: true, checkpoint, "commit");
        return StoragePreferenceState.Of(TokenOf(next), origin);
    }

    /// <summary>
    /// The correction's first use: the receipt (Publishing, FirstUse), the
    /// authority's temporary file read back, one move into place (there was no
    /// authority), then the receipt (Published).
    /// </summary>
    private static StoragePreferenceState PublishFirstUse(StorageLayout layout, StorageCompressionValue value, StoragePreferenceOrigin origin,
        Action<string>? checkpoint)
    {
        var id = StorageFiles.NewId();
        var temporary = TemporaryPrefix + StorageFiles.NewId()[..12];
        var receipt = new StorageCompressionPreferenceReceipt(StorageCompressionPreferenceReceipt.CurrentFormat, id,
            StorageCompressionPreferenceReceipt.Publishing, StorageCompressionPreferenceReceipt.FirstUse, temporary, null);
        WriteVerified(layout, ReceiptPath(layout), receipt, ReceiptFile + "." + StorageFiles.NewId() + ".tmp", overwrite: true, checkpoint, "first-use:receipt");
        var record = new StorageCompressionPreferenceRecord(StorageCompressionPreferenceRecord.CurrentFormat, value.ToString(), 1, origin.ToString(), id);
        WriteVerified(layout, AuthorityPath(layout), record, temporary, overwrite: false, checkpoint, "first-use:authority");
        TryComplete(layout, receipt, checkpoint);
        return StoragePreferenceState.Of(TokenOf(record), origin);
    }

    /// <summary>
    /// The correction's recovery: the authority path was checked (a plain
    /// file, or absent); its bytes are preserved by a bounded, streamed copy
    /// compared byte for byte; then the receipt (Publishing, Recovery), the
    /// replacement read back, one atomic replace (the authority is never
    /// absent), and the receipt (Published). Revision 1 under a new id.
    /// </summary>
    private static StoragePreferenceCommit Recover(StorageLayout layout, StorageCompressionValue value, bool preserve, Action<string>? checkpoint,
        Func<DateTime> utcNow)
    {
        string? preserved = null;
        if (preserve)
        {
            var source = AuthorityPath(layout);
            if (new FileInfo(source).Length > MaximumPreservedBytes)
                return new(StoragePreferenceCommitKind.Refused, null, TooLargeReason, StoragePreferenceRepair.ByHand);
            // A copy already kept whose bytes equal the authority's now is reused, so a repeated
            // choice after a failed publication copies nothing again. Other copies are left as they are (never removed).
            preserved = Reusable(layout, source, out var copies);
            if (preserved is not null)
            {
                checkpoint?.Invoke("recovery:reused");
            }
            else
            {
                if (copies >= MaximumPreservedCopies)
                    return new(StoragePreferenceCommitKind.Refused, null, CopiesReason, StoragePreferenceRepair.ByHand);
                preserved = PreservedPrefix + utcNow().ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + "-" +
                    StorageFiles.NewId()[..12] + ".json";
                if (!CopyVerified(source, Path.Combine(layout.ConfigDirectory, preserved), MaximumPreservedBytes))
                    return new(StoragePreferenceCommitKind.Refused, null, PreserveReason, StoragePreferenceRepair.Choose);
                checkpoint?.Invoke("recovery:preserved");
            }
        }
        var id = StorageFiles.NewId();
        var temporary = TemporaryPrefix + StorageFiles.NewId()[..12];
        var receipt = new StorageCompressionPreferenceReceipt(StorageCompressionPreferenceReceipt.CurrentFormat, id,
            StorageCompressionPreferenceReceipt.Publishing, StorageCompressionPreferenceReceipt.Recovery, temporary, preserved);
        WriteVerified(layout, ReceiptPath(layout), receipt, ReceiptFile + "." + StorageFiles.NewId() + ".tmp", overwrite: true, checkpoint, "recovery:receipt");
        var record = new StorageCompressionPreferenceRecord(StorageCompressionPreferenceRecord.CurrentFormat, value.ToString(), 1,
            StoragePreferenceOrigin.Explicit.ToString(), id);
        WriteVerified(layout, AuthorityPath(layout), record, temporary, overwrite: preserve, checkpoint, "recovery:authority");
        TryComplete(layout, receipt, checkpoint);
        return Committed(StoragePreferenceState.Of(TokenOf(record), StoragePreferenceOrigin.Explicit));
    }

    /// <summary>
    /// The name of a preserved copy in the settings
    /// folder (its own grammar, a plain file) whose bytes equal
    /// <paramref name="source"/>'s now; null when none does.
    /// <paramref name="copies"/> counts the preserved copies found. Read
    /// only: nothing is changed or removed.
    /// </summary>
    private static string? Reusable(StorageLayout layout, string source, out int copies)
    {
        copies = 0;
        var length = new FileInfo(source).Length;
        foreach (var path in Directory.EnumerateFiles(layout.ConfigDirectory, PreservedPrefix + "*"))
        {
            var name = Path.GetFileName(path);
            if (!IsPreservedName(name) || ShapeOf(path) != Shape.File)
                continue;
            copies++;
            if (new FileInfo(path).Length == length && SameBytes(source, path))
                return name;
        }
        return null;
    }

    /// <summary>The receipt set to Published (its temporary name dropped). A failure leaves it Publishing, which a load completes.</summary>
    private static void TryComplete(StorageLayout layout, StorageCompressionPreferenceReceipt receipt, Action<string>? checkpoint)
    {
        try
        {
            WriteVerified(layout, ReceiptPath(layout), receipt with { State = StorageCompressionPreferenceReceipt.Published, TemporaryName = null },
                ReceiptFile + "." + StorageFiles.NewId() + ".tmp", overwrite: true, checkpoint, "published");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// A temporary file in the settings folder, created new, flushed, read
    /// back and compared, then moved over (or, with <paramref name="overwrite"/>
    /// false, into) <paramref name="target"/>. A failed write removes its own
    /// temporary file; a crash leaves it, and only a receipt that names it
    /// lets a later load remove it.
    /// </summary>
    private static void WriteVerified<T>(StorageLayout layout, string target, T value, string temporaryName, bool overwrite, Action<string>? checkpoint,
        string point)
    {
        var bytes = StorageFiles.Bytes(value);
        if (bytes.Length > MaximumBytes)
            throw new IOException("A compression setting record is over its bound.");
        var temporary = Path.Combine(layout.ConfigDirectory, temporaryName);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            checkpoint?.Invoke(point + ":written");
            if (!ReadsBack(temporary, bytes))
                throw new IOException("A compression setting record did not read back.");
            File.Move(temporary, target, overwrite);
            checkpoint?.Invoke(point + ":moved");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (ShapeOf(temporary) == Shape.File)
                StorageFiles.TryDeleteFile(temporary);
            throw;
        }
    }

    private static bool ReadsBack(string path, byte[] expected)
    {
        var info = new FileInfo(path);
        if (!info.Exists || StorageFiles.IsLink(info) || info.Length != expected.Length)
            return false;
        return File.ReadAllBytes(path).AsSpan().SequenceEqual(expected);
    }

    /// <summary>
    /// The correction's preservation: a streamed copy in 64 KiB buffers to a
    /// new file (created only if absent), flushed, then compared with the
    /// source the same way. No whole-file read. A copy that fails or differs
    /// is this attempt's own new file and is removed; the source is never touched.
    /// </summary>
    internal static bool CopyVerified(string source, string destination, long bound)
    {
        const int Chunk = 64 * 1024;
        var created = false;
        var ok = false;
        var buffer = ArrayPool<byte>.Shared.Rent(Chunk);
        var other = ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (from.Length > bound)
                    return false;
                using var to = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                long total = 0;
                int read;
                while ((read = from.Read(buffer, 0, Chunk)) > 0)
                {
                    total += read;
                    if (total > bound)
                        return false;
                    to.Write(buffer, 0, read);
                }
                to.Flush(flushToDisk: true);
            }
            ok = SameBytes(source, destination);
            return ok;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(other);
            if (created && !ok)
                StorageFiles.TryDeleteFile(destination);
        }
    }

    /// <summary>
    /// Two files compared byte for byte, streamed in 64 KiB buffers (no
    /// whole-file read). False when they differ or either cannot be read.
    /// </summary>
    internal static bool SameBytes(string leftPath, string rightPath)
    {
        const int Chunk = 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(Chunk);
        var other = ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            using var left = new FileStream(leftPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var right = new FileStream(rightPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (left.Length != right.Length)
                return false;
            while (true)
            {
                var count = left.ReadAtLeast(buffer.AsSpan(0, Chunk), Chunk, throwOnEndOfStream: false);
                if (count == 0)
                    return right.Read(other, 0, 1) == 0;
                if (right.ReadAtLeast(other.AsSpan(0, count), count, throwOnEndOfStream: false) != count ||
                    !buffer.AsSpan(0, count).SequenceEqual(other.AsSpan(0, count)))
                    return false;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(other);
        }
    }

    /// <summary>The largest saved configuration file the migration reads.</summary>
    public const int MaximumConfigurationBytes = 1024 * 1024;

    /// <summary>
    /// The saved Dalamud configuration's <c>CompressNewFiles</c>,
    /// with a bounded JSON read (not the deserialized bool, which cannot tell
    /// a missing property from <c>false</c>). Never throws.
    /// </summary>
    public static StorageMigrationInput ReadConfiguration(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return StorageMigrationInput.Unreadable;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return Directory.Exists(path) ? StorageMigrationInput.Unreadable : StorageMigrationInput.Unset;
            if (StorageFiles.IsLink(info) || info.Length is 0 or > MaximumConfigurationBytes)
                return StorageMigrationInput.Unreadable;
            var bytes = File.ReadAllBytes(path);
            var text = bytes.AsMemory();
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                text = text[3..];
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return StorageMigrationInput.Unreadable;
            if (!document.RootElement.TryGetProperty("CompressNewFiles", out var property))
                return StorageMigrationInput.Unset;
            return property.ValueKind switch
            {
                JsonValueKind.True => StorageMigrationInput.On,
                JsonValueKind.False => StorageMigrationInput.Off,
                JsonValueKind.Null => StorageMigrationInput.Unset,
                _ => StorageMigrationInput.Unreadable,
            };
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or System.Security.SecurityException)
        {
            return StorageMigrationInput.Unreadable;
        }
    }
}

/// <summary>
/// One load's preference cache and its pending explicit
/// choice. <see cref="Refresh"/> is one bounded read (no file rescan), used
/// by the worker before each file and at each cheap poll, and by the Storage
/// section through a 2 s snapshot. A pending choice lives in memory only and
/// is never claimed to survive an unload or a crash.
/// </summary>
public sealed class StoragePreferenceCache
{
    public const string NotSavedYet = "Not saved yet: waiting for another game process.";

    public const string UnloadProblem =
        "RSC storage: the compression choice was not saved: another game process held the storage records. Choose it again.";

    private readonly StorageLayout layout;
    private readonly Action<string>? problem;
    private readonly object sync = new();
    private StoragePreferenceState state = StoragePreferenceState.Unavailable(StoragePreferences.NotSetUpReason, StoragePreferenceRepair.Wait);
    private string? logged;
    private bool? pending;
    // The pending choice's own request id; an older request never settles or marks a newer one.
    private long pendingId;
    private long lastId;
    private bool waiting;
    // A choice refused because only the owner can repair it by hand; kept until the authority is available.
    private string? byHand;

    /// <param name="layout">The settings folder's layout.</param>
    /// <param name="problem">Logs a Problem line: once per change to an unavailable reason.</param>
    public StoragePreferenceCache(StorageLayout layout, Action<string>? problem)
    {
        this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
        this.problem = problem;
    }

    /// <summary>The last value read or committed.</summary>
    public StoragePreferenceState State
    {
        get
        {
            lock (sync)
                return state;
        }
    }

    /// <summary>The owner's explicit choice not yet committed, if any.</summary>
    public bool? Pending
    {
        get
        {
            lock (sync)
                return pending;
        }
    }

    /// <summary>True while the pending choice found the record lock held elsewhere ("Not saved yet").</summary>
    public bool Waiting
    {
        get
        {
            lock (sync)
                return pending is not null && waiting;
        }
    }

    /// <summary>One bounded read of the authority (and its receipt); the cache then holds it.</summary>
    public StoragePreferenceState Refresh() => Set(StoragePreferences.Current(layout));

    /// <summary>Holds <paramref name="next"/> (a commit's result, or a read). An unavailable reason is logged once as a Problem.</summary>
    public StoragePreferenceState Set(StoragePreferenceState next)
    {
        ArgumentNullException.ThrowIfNull(next);
        string? log = null;
        lock (sync)
        {
            // After a by-hand refusal (for example the preserved-copy bound) the unavailable preference says
            // what actually repairs it, not that a checkbox does.
            if (next.Available)
                byHand = null;
            else if (byHand is not null && next.Repair != StoragePreferenceRepair.Wait)
                next = next with { Reason = byHand, Repair = StoragePreferenceRepair.ByHand };
            state = next;
            if (next.Available)
                logged = null;
            else if (next.Reason != logged && next.Reason is not StoragePreferences.BusyReason)
                log = logged = next.Reason;
        }
        if (log is not null)
            problem?.Invoke("RSC storage: stored-file work is paused: " + log + ".");
        return next;
    }

    /// <summary>True only while the authority reads exactly <paramref name="token"/> (no lock taken).</summary>
    public bool IsCurrent(StoragePreferenceToken token) => StoragePreferences.IsCurrent(layout, token);

    /// <summary>
    /// Keep only the newest pending <paramref name="on"/> choice.
    /// Return the request ID so the caller can track this choice through
    /// <see cref="Wait"/> and <see cref="Settled"/>.
    /// </summary>
    public long Choose(bool on)
    {
        lock (sync)
        {
            pending = on;
            pendingId = ++lastId;
            waiting = false;
            return pendingId;
        }
    }

    /// <summary>The pending choice <paramref name="id"/> met a held record lock (a newer choice is not marked).</summary>
    public void Wait(long id)
    {
        lock (sync)
        {
            if (pending is not null && pendingId == id)
                waiting = true;
        }
    }

    /// <summary>
    /// The choice <paramref name="id"/> was committed or refused: it is no
    /// longer pending. Only that request's own id settles
    /// it; a newer choice stays pending even when its value is the same.
    /// </summary>
    public void Settled(long id)
    {
        lock (sync)
        {
            if (pending is not null && pendingId == id)
            {
                pending = null;
                waiting = false;
            }
        }
    }

    /// <summary>A choice was refused with a repair only the owner can make by hand (shown until the authority is available).</summary>
    public void RefusedByHand(string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        StoragePreferenceState current;
        lock (sync)
        {
            byHand = reason;
            current = state;
        }
        Set(current);
    }

    /// <summary>Any pending choice is dropped (a commit made outside the queue settled it).</summary>
    public void Clear()
    {
        lock (sync)
        {
            pending = null;
            waiting = false;
        }
    }

    /// <summary>
    /// At unload a pending choice is not saved. Returns the one
    /// Problem line to log (and forgets the choice), or null when nothing was pending.
    /// </summary>
    public string? AtUnload()
    {
        lock (sync)
        {
            if (pending is null)
                return null;
            pending = null;
            waiting = false;
            return UnloadProblem;
        }
    }

    /// <summary>
    /// The Storage section's line for the setting: the pending choice's wait,
    /// or why the preference is unavailable and what actually repairs it
    /// (implementation note 3: a checkbox is never promised where it cannot help).
    /// Null when there is nothing to say.
    /// </summary>
    public static string? Line(StoragePreferenceState state, bool? pending, bool waiting)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (pending is not null)
            return waiting ? NotSavedYet : null;
        if (state.Available)
            return null;
        return state.Repair switch
        {
            StoragePreferenceRepair.ByHand =>
                $"The compression setting cannot be used ({state.Reason}); RSC is not changing compression. Choosing On or Off cannot fix this: " +
                $"move {StoragePreferences.AuthorityFile} or {StoragePreferences.ReceiptFile} out of the plugin's settings folder by hand, then reload the plugin.",
            StoragePreferenceRepair.Wait =>
                $"The compression setting is not set up yet ({state.Reason}); RSC is not changing compression. Choose On or Off to set it now.",
            _ when state.Reason == StoragePreferences.UnreadableReason =>
                "The compression setting could not be read; RSC is not changing compression. Choose On or Off to replace it.",
            _ => $"The compression setting cannot be used ({state.Reason}); RSC is not changing compression. Choose On or Off to replace it.",
        };
    }
}
