using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Actors.Humans;

// A human look is an own format-3 bundle in the normal
// appearance catalogue. Upload, Publish, Unpublish and Delete are four
// separate operations, each one request kind; none combines another. Nothing
// here touches the game, a provider or the local catalogue's files beyond
// the read-only holds an upload takes.

/// <summary>The Upload entry gate, checked before any request.</summary>
public static class HumanUploadGate
{
    public const string NotSyncReady = "connect and wait until the connection is SyncReady";
    public const string NotSignedIn = "not signed in to the RSC server";

    /// <summary>
    /// Null when an upload may start: connected at <see cref="ServerConnectionState.SyncReady"/>
    /// and signed in. This is new in I1; the normal upload has only the
    /// transfer client's own gate and a valid owner.
    /// </summary>
    public static string? Refusal(ServerConnectionState state, RscUserId? self)
    {
        if (state != ServerConnectionState.SyncReady)
            return NotSyncReady;
        return self is { IsValid: true } ? null : NotSignedIn;
    }
}

public enum HumanLookUploadStatus
{
    /// <summary>Refused or failed before or during the upload; nothing was committed.</summary>
    NotUploaded,
    /// <summary>A new bundle: committed, private (unpublished), named with the entry's label.</summary>
    Uploaded,
    /// <summary>A new bundle: committed and private, but the name could not be set.</summary>
    UploadedUnnamed,
    /// <summary>The identical bundle already existed: nothing was edited; its name, publication and metadata are unchanged.</summary>
    AlreadyExisted,
    /// <summary>The identical bundle already existed, owned and unnamed: only its name was set.</summary>
    AlreadyExistedNamed,
    /// <summary>
    /// A commit request was in flight when the upload ended without a
    /// definite answer, so the bundle may or may not have been committed
    /// (a new bundle starts private; an identical bundle that already existed
    /// keeps its publication state). No publication edit was sent; nothing is
    /// retried or deleted.
    /// </summary>
    CommitUncertain,
}

public sealed record HumanLookUploadOutcome(HumanLookUploadStatus Status, ContentHash? BundleId, string Line);

/// <summary>One row of the normal catalogue, classified through its manifest.</summary>
public sealed record HumanLookRow(AppearanceBundleSummary Bundle, int? FormatVersion, bool IsOwn)
{
    /// <summary>A format-3 bundle (a human package): a human look.</summary>
    public bool IsHumanLook => FormatVersion == AppearanceLimits.HumanPackageFormatVersion;

    /// <summary>
    /// An own (as classified), published human look. The UI decides with
    /// <see cref="HumanLookSelection.CanUseInActors"/> and the current signed-in
    /// id instead, never this classification-time value (the server checks again).
    /// </summary>
    public bool CanUseInActors => IsHumanLook && IsOwn && Bundle.Published;

}

/// <summary>The normal catalogue operations on human looks, each a single request kind.</summary>
public static class HumanLookCatalogue
{
    public const string Kind = "Human look";
    public const string StillReferenced =
        "A human actor placed from this look still uses it. Delete that actor in Actors first; nothing was changed.";

    /// <summary>The client's courtesy guard; the server's 409 stays authoritative for other scenes and races.</summary>
    public const string UsedHere =
        "A human actor in this scene uses this look. Delete that actor in Actors first; nothing was sent. " +
        "The server also refuses while a human elsewhere uses it.";

    /// <summary>
    /// Whether a commit may have happened when an upload ended without
    /// success. A commit request (the first or the final one) was in flight at
    /// <paramref name="lastPhase"/>, and only a definite refusal from the
    /// server proves it did not commit; a lost or unreadable answer does not.
    /// </summary>
    public static bool CommitMayHaveHappened(AppearanceUploadPhase? lastPhase, AppearanceTransferStatus status) =>
        status != AppearanceTransferStatus.Succeeded &&
        lastPhase is AppearanceUploadPhase.CheckingServer or AppearanceUploadPhase.Finishing &&
        status is not (AppearanceTransferStatus.InvalidCredentials or AppearanceTransferStatus.Forbidden or
            AppearanceTransferStatus.StorageQuota or AppearanceTransferStatus.EntryLimit or AppearanceTransferStatus.MissingBlobs or
            AppearanceTransferStatus.RevisionTargetExists or AppearanceTransferStatus.ReplacedNotFound or AppearanceTransferStatus.Refused or
            AppearanceTransferStatus.InvalidMetadata or AppearanceTransferStatus.BlobCorrupt or AppearanceTransferStatus.BlobUnavailable);

    /// <summary>The text after an upload that ended without success (never "nothing was committed" when that is not known).</summary>
    public static string UploadFailed(AppearanceUploadPhase? lastPhase, AppearanceTransferStatus status, string shortId) =>
        CommitMayHaveHappened(lastPhase, status)
            ? $"upload unconfirmed: the upload ended {status} while a commit request was in flight, so bundle {shortId} may or may not " +
              "have been committed. A new bundle starts private; an identical bundle that already existed keeps its published state. " +
              "No publication edit was sent; nothing is retried or deleted. Press Refresh in My appearances to see its state."
            : lastPhase is null
                ? $"upload failed: the upload ended {status} before any request was sent. Nothing was committed, and no publication edit was sent."
                : $"upload failed: the upload ended {status}; the server did not commit it. Nothing was committed, and no publication edit was sent.";

    /// <summary>
    /// Uploads a built package as an own bundle and never publishes it. The
    /// members are written as temporary cache files and the entry's files are
    /// held in the local store (read only) while they are sent, both released
    /// before this returns. Naming follows the normal upload's rule: a new
    /// bundle gets the entry's label and stays unpublished; an identical
    /// existing bundle that is the owner's and unnamed gets only the name;
    /// any other identical existing bundle is left exactly as it is.
    /// </summary>
    /// <para><paramref name="progress"/> (optional, display only) is told U2 to U4 from the transfer's own phases and file reports.</para>
    public static async Task<HumanLookUploadOutcome> UploadAsync(HumanSharedPackage package, string label, RscUserId self,
        HumanCatalogueStore store, AppearanceBlobCache cache, AppearanceTransferClient transfer, CancellationToken cancellationToken,
        Action<HumanLookUploadProgress>? progress = null, bool actorStage = false, Func<ServerConnectionSettings,bool>? authorized = null,
        IReadOnlyDictionary<ContentHash,string>? stagedFiles=null, Guid? requiredStage=null, Action<Guid>? stagedAt=null)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(transfer);
        var id = package.Manifest.BundleId;
        var name = label?.Trim() ?? string.Empty;
        var temporary = new List<string>();
        var stored = new List<HumanCatalogueHold>();
        AppearanceTransferResult upload;
        var missing = -1;
        long? estimate=null;
        AppearanceUploadPhase? reached = null;
        try
        {
            var sources = new Dictionary<ContentHash, string>();
            foreach (var (hash, bytes) in package.MemberBytes)
            {
                var path = cache.NewTemporaryPath(hash, "hv6");
                await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
                temporary.Add(path);
                sources[hash] = path;
            }
            foreach (var blob in package.StoredFiles)
            {
                if(actorStage && stagedFiles!=null && ContentHash.TryParse(blob.Hash,out var converted) &&
                    stagedFiles.TryGetValue(converted,out var source))
                {
                    sources[converted]=source;
                    continue;
                }
                var (hold, problem) = await store.HoldAsync(blob, cancellationToken).ConfigureAwait(false);
                if (hold is null)
                    return new(HumanLookUploadStatus.NotUploaded, null,
                        $"upload refused: a stored file of the entry {problem} ({blob.Hash[..8]}). Nothing was uploaded.");
                stored.Add(hold);
                if (ContentHash.TryParse(hold.Hash, out var hash))
                    sources[hash] = hold.FilePath;
            }
            var total = package.Manifest.Blobs.Count;
            upload = await transfer.UploadBundleAsync(package.Manifest, sources, cancellationToken: cancellationToken, actorStage: actorStage, authorized:authorized,requiredStage:requiredStage,stagedAt:stagedAt, estimate:size=>estimate=size,
                phase: phase =>
                {
                    // The phase is recorded first and exactly as before: CommitMayHaveHappened reads it.
                    reached = phase;
                    AppearanceProgress.Report(progress, new HumanLookUploadProgress(phase switch
                    {
                        AppearanceUploadPhase.CheckingServer => HumanLookUploadStage.CheckingServer,
                        AppearanceUploadPhase.UploadingFiles => HumanLookUploadStage.UploadingFiles,
                        _ => HumanLookUploadStage.Finishing,
                    }, total, missing) { EstimatedNewBytes=estimate });
                },
                missing: count => missing = count,
                progress: progress is null
                    ? null
                    : file => AppearanceProgress.Report(progress,
                        new HumanLookUploadProgress(HumanLookUploadStage.UploadingFiles, total, missing, file) { EstimatedNewBytes=estimate })).ConfigureAwait(false);
        }
        finally
        {
            foreach (var hold in stored)
                hold.Dispose();
            foreach (var path in temporary)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The cache removes its temporary files at the next start.
                }
            }
        }
        var shortId = package.ShortId;
        if (actorStage && upload.Status==AppearanceTransferStatus.ServerBusy && upload.ServerCode=="sharingPaused")
            return new(HumanLookUploadStatus.NotUploaded,null,"Human sharing is temporarily paused by the server.");
        if (upload.Status != AppearanceTransferStatus.Succeeded)
            return CommitMayHaveHappened(reached, upload.Status)
                ? new(HumanLookUploadStatus.CommitUncertain, id, UploadFailed(reached, upload.Status, shortId))
                : new(HumanLookUploadStatus.NotUploaded, null, UploadFailed(reached, upload.Status, shortId));
        if (actorStage)
        {
            AppearanceProgress.Report(progress,new HumanLookUploadProgress(HumanLookUploadStage.Finishing)
                { EstimatedNewBytes=estimate });
            return new(HumanLookUploadStatus.Uploaded,id,"Ready to share.");
        }
        var counts = $"format 3, {package.Manifest.Blobs.Count} blob(s), {Math.Max(missing, 0)} uploaded, " +
            $"Customize+ {(package.ProfileIncluded ? "included" : "none")}";
        if (upload.AlreadyExisted)
        {
            // The identical bundle is the existing entry: its publication and metadata stay as they are.
            var list = await transfer.ListBundlesAsync(CancellationToken.None).ConfigureAwait(false);
            var existing = list.Bundles.FirstOrDefault(bundle => bundle.BundleId == id);
            if (existing is { Name.Length: 0 } && existing.Owner == self.Value && AppearanceAuthoring.IsValidName(name) &&
                (await transfer.UpdateBundleAsync(id, new AppearanceBundleEdit(Name: name), CancellationToken.None).ConfigureAwait(false)).Succeeded)
                return new(HumanLookUploadStatus.AlreadyExistedNamed, id,
                    $"bundle {shortId} already existed unnamed ({counts}); it was given the entry's label. Its published state is unchanged.");
            return new(HumanLookUploadStatus.AlreadyExisted, id,
                $"bundle {shortId} already existed ({counts}); nothing was changed: its name and published state are as they were.");
        }
        // The name is mutable metadata outside the bundle id; the new bundle is unpublished either way.
        var named = AppearanceAuthoring.IsValidName(name) &&
            (await transfer.UpdateBundleAsync(id, new AppearanceBundleEdit(Name: name), CancellationToken.None).ConfigureAwait(false)).Succeeded;
        return named
            ? new(HumanLookUploadStatus.Uploaded, id, $"uploaded as bundle {shortId} ({counts}); private until you publish it.")
            : new(HumanLookUploadStatus.UploadedUnnamed, id,
                $"uploaded as bundle {shortId} ({counts}), but setting the name was not confirmed; it is private and may be unnamed.");
    }

    /// <summary>Publish: only <c>Published: true</c> is sent.</summary>
    public static Task<AppearanceTransferResult> PublishAsync(AppearanceTransferClient transfer, ContentHash bundleId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        return transfer.UpdateBundleAsync(bundleId, new AppearanceBundleEdit(Published: true), cancellationToken);
    }

    /// <summary>Unpublish: only <c>Published: false</c> is sent; the stored look stays in the catalogue (never deleted here).</summary>
    public static Task<AppearanceTransferResult> UnpublishAsync(AppearanceTransferClient transfer, ContentHash bundleId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        return transfer.UpdateBundleAsync(bundleId, new AppearanceBundleEdit(Published: false), cancellationToken);
    }

    /// <summary>Delete: the only operation here that sends a delete. The caller confirms it first.</summary>
    public static Task<AppearanceTransferResult> DeleteAsync(AppearanceTransferClient transfer, ContentHash bundleId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        return transfer.DeleteBundleAsync(bundleId, cancellationToken);
    }

    /// <summary>
    /// The text shown after Publish, Unpublish or Delete on a human look. A
    /// 409 is shown as its reason (a human actor still uses the look); nothing
    /// is retried.
    /// </summary>
    public static string Outcome(AppearanceTransferResult result, string success)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Succeeded)
            return success;
        return result.Status == AppearanceTransferStatus.StillReferenced ? StillReferenced : result.Message;
    }

    /// <summary>Classifies one listed bundle by its manifest's format (null when the manifest could not be read).</summary>
    public static HumanLookRow Classify(AppearanceBundleSummary bundle, AppearanceBundleManifest? manifest, RscUserId? self)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        return new(bundle, manifest?.FormatVersion, self is { IsValid: true } me && bundle.Owner == me.Value);
    }

    /// <summary>
    /// Lists the catalogue and reads each bundle's manifest (no blobs) with
    /// <see cref="AppearanceManifestReadOptions.AllowHumanPackages"/>, the
    /// listing carrying no format. A manifest that cannot be read leaves its
    /// row unclassified (never a human look).
    /// </summary>
    public static async Task<(AppearanceTransferResult Result, IReadOnlyList<HumanLookRow> Rows)> LoadAsync(
        AppearanceTransferClient transfer, RscUserId? self, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        var list = await transfer.ListBundlesAsync(cancellationToken).ConfigureAwait(false);
        if (!list.Result.Succeeded)
            return (list.Result, []);
        var rows = new List<HumanLookRow>(list.Bundles.Count);
        foreach (var bundle in list.Bundles)
        {
            var read = await transfer.GetManifestAsync(bundle.BundleId, cancellationToken, AppearanceManifestReadOptions.AllowHumanPackages)
                .ConfigureAwait(false);
            rows.Add(Classify(bundle, read.Manifest, self));
        }
        return (list.Result, rows);
    }
}

/// <summary>Upload &amp; Publish: how one combined action ended.</summary>
public enum HumanLookUploadPublishStatus
{
    /// <summary>The upload was refused or failed and nothing was committed: nothing was published or chosen.</summary>
    NotUploaded,
    /// <summary>The commit answer was lost: the bundle may or may not exist. Nothing was published or chosen.</summary>
    UploadUncertain,
    /// <summary>The upload is confirmed, but its own bundle could not be confirmed in the catalogue: no publication edit was sent.</summary>
    NotPublished,
    /// <summary>The upload is confirmed; the server definitely refused the publication. Nothing is retried or undone.</summary>
    PublishRejected,
    /// <summary>The upload is confirmed; the publication's answer was lost, so it may or may not have been published.</summary>
    PublishUnknown,
    /// <summary>The signed-in connection changed before the look was chosen: nothing was chosen (anything already confirmed stays).</summary>
    Obsolete,
    /// <summary>Published (or already published), but the refreshed catalogue could not offer it, so it was not chosen.</summary>
    PublishedNotChosen,
    /// <summary>Published and chosen for Actors. Nothing was placed.</summary>
    Ready,
}

/// <summary>What Upload &amp; Publish did. <c>PublishSent</c>: a publication edit was sent (its answer is in the status).</summary>
public sealed record HumanLookUploadPublishOutcome(HumanLookUploadPublishStatus Status, ContentHash? BundleId, bool PublishSent, string Line);

/// <summary>
/// Upload &amp; Publish: one action that runs the existing steps in
/// order and stops at the first one that is not confirmed. The upload is
/// <see cref="HumanLookCatalogue.UploadAsync"/> unchanged (it never publishes);
/// then the catalogue is read to confirm the bundle is the signed-in account's
/// own; a private bundle gets one <see cref="HumanLookCatalogue.PublishAsync"/>
/// (an already published one gets no edit); then the catalogue is reloaded
/// through <see cref="HumanLookCatalogue.LoadAsync"/> and the look is chosen
/// through <see cref="HumanLookSelection"/>. Nothing is retried, unpublished,
/// deleted or placed. <paramref name="current"/> is the caller's check that
/// the signed-in connection the action started on is still the current one;
/// it is asked before the publication edit, before the reload is applied and
/// before the look is chosen.
/// </summary>
public static class HumanLookUploadPublish
{
    public const string ReadyPrefix = "Ready in Actors: ";
    public const string NothingPublished = " Nothing was published or chosen for Actors.";

    /// <summary>
    /// True when a failed publication edit was definitely not applied (a
    /// refusal, or no request sent); false when its answer may have been lost.
    /// </summary>
    public static bool PublishDefinitelyRefused(AppearanceTransferStatus status) =>
        status is AppearanceTransferStatus.Disabled or AppearanceTransferStatus.InvalidCredentials or AppearanceTransferStatus.Redirected or
            AppearanceTransferStatus.NotFound or AppearanceTransferStatus.Forbidden or AppearanceTransferStatus.Refused or
            AppearanceTransferStatus.StillReferenced or AppearanceTransferStatus.InvalidMetadata or AppearanceTransferStatus.ServerBusy;

    /// <para><paramref name="progress"/> (optional, display only) is told U5a, U5b and U6 at the existing steps; no request is added, reordered or retried.</para>
    public static async Task<HumanLookUploadPublishOutcome> RunAsync(Func<CancellationToken, Task<HumanLookUploadOutcome>> upload, RscUserId self,
        AppearanceTransferClient transfer, HumanLookSelection selection, Func<bool> current, CancellationToken cancellationToken,
        Action<HumanLookUploadProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(upload);
        ArgumentNullException.ThrowIfNull(transfer);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(current);
        var uploaded = await upload(cancellationToken).ConfigureAwait(false);
        // Only a confirmed upload of a known bundle goes on; a failed or uncertain one never publishes or chooses.
        if (uploaded.Status == HumanLookUploadStatus.CommitUncertain)
            return new(HumanLookUploadPublishStatus.UploadUncertain, uploaded.BundleId, false, uploaded.Line + NothingPublished);
        if (uploaded.Status == HumanLookUploadStatus.NotUploaded || uploaded.BundleId is not { } id)
            return new(HumanLookUploadPublishStatus.NotUploaded, null, false, uploaded.Line + NothingPublished);
        var shortId = id.Value[..8];
        if (!current())
            return Obsolete(id, false, $"bundle {shortId} was uploaded, but the connection or account changed, so it was not published or chosen.");
        // The bundle's owner and publication state, read now: only the signed-in account's own bundle is published.
        AppearanceProgress.Report(progress, new HumanLookUploadProgress(HumanLookUploadStage.CheckingOwnership));
        var list = await transfer.ListBundlesAsync(cancellationToken).ConfigureAwait(false);
        if (!list.Result.Succeeded)
            return new(HumanLookUploadPublishStatus.NotPublished, id, false,
                $"bundle {shortId} was uploaded, but the catalogue could not be read ({list.Result.Status}), so no publication edit was sent. " +
                "Publish it in My appearances.");
        var listed = list.Bundles.FirstOrDefault(bundle => bundle.BundleId == id);
        if (listed is null || listed.Owner != self.Value)
            return new(HumanLookUploadPublishStatus.NotPublished, id, false,
                $"bundle {shortId} was uploaded, but it is not listed as your own, so no publication edit was sent.");
        var sent = false;
        if (!listed.Published)
        {
            if (!current())
                return Obsolete(id, false, $"bundle {shortId} was uploaded, but the connection or account changed, so it was not published or chosen.");
            sent = true;
            AppearanceProgress.Report(progress, new HumanLookUploadProgress(HumanLookUploadStage.Publishing));
            var published = await HumanLookCatalogue.PublishAsync(transfer, id, cancellationToken).ConfigureAwait(false);
            if (!published.Succeeded)
                return PublishDefinitelyRefused(published.Status)
                    ? new(HumanLookUploadPublishStatus.PublishRejected, id, true,
                        $"bundle {shortId} was uploaded, but publishing it was refused ({HumanLookCatalogue.Outcome(published, string.Empty)}). " +
                        "It stays private and was not chosen for Actors; nothing is retried or undone.")
                    : new(HumanLookUploadPublishStatus.PublishUnknown, id, true,
                        $"bundle {shortId} was uploaded, but the publication's answer was lost ({published.Status}): it may or may not be published. " +
                        "It was not chosen for Actors; nothing is retried or undone. Press Refresh in My appearances to see its state.");
        }
        var state = sent ? "published" : "already published";
        AppearanceProgress.Report(progress, new HumanLookUploadProgress(HumanLookUploadStage.Refreshing, AlreadyPublished: !sent));
        // The existing reload and selection path: a newer load (or another account's) is never replaced by this one.
        var ticket = selection.BeginLoad();
        var (loadResult, rows) = await HumanLookCatalogue.LoadAsync(transfer, self, cancellationToken).ConfigureAwait(false);
        if (!current())
            return Obsolete(id, sent, $"bundle {shortId} was {state}, but the connection or account changed, so it was not chosen for Actors.");
        if (!loadResult.Succeeded || !selection.CompleteLoad(ticket, self, rows))
            return new(HumanLookUploadPublishStatus.PublishedNotChosen, id, sent,
                $"bundle {shortId} was {state}, but the human looks could not be refreshed, so it was not chosen for Actors. " +
                "Press Load my human looks in Actors.");
        if (!current())
            return Obsolete(id, sent, $"bundle {shortId} was {state}, but the connection or account changed, so it was not chosen for Actors.");
        selection.Choose(id);
        if (selection.Chosen(self) is not { } chosen || chosen.Bundle.BundleId != id)
            return new(HumanLookUploadPublishStatus.PublishedNotChosen, id, sent,
                $"bundle {shortId} was {state}, but the refreshed list does not offer it as your own published human look, so it is not chosen for Actors.");
        return new(HumanLookUploadPublishStatus.Ready, id, sent,
            $"{ReadyPrefix}\"{HumanLookSelection.Name(chosen)}\" (bundle {shortId}) is {state} to the group and chosen. " +
            "Open Actors and press Place human here to place it.");
    }

    private static HumanLookUploadPublishOutcome Obsolete(ContentHash id, bool sent, string line) =>
        new(HumanLookUploadPublishStatus.Obsolete, id, sent, line);
}

/// <summary>
/// The last classified catalogue rows and the look chosen for Actors.
/// Ownership is checked against the signed-in id given at each read, never
/// the id a row was classified with, and only the newest load is kept: an
/// older load finishing late, or rows loaded for another account, never
/// offer a look as the current account's own. State only: it reads and
/// sends nothing.
/// </summary>
public class HumanLookSelection
{
    public const string LoadedForAnother = "The human looks were loaded for another account (or before sign-in). Press Load my human looks.";
    public const string NotSignedIn = "Sign in to the RSC server to use your human looks.";

    private readonly object gate = new();
    private IReadOnlyList<HumanLookRow> rows = [];
    private RscUserId? loadedFor;
    private ContentHash? chosen;
    private long issued;
    private long applied;

    /// <summary>Every row of the newest applied load, unfiltered.</summary>
    public IReadOnlyList<HumanLookRow> Rows
    {
        get
        {
            lock (gate)
                return rows;
        }
    }

    /// <summary>A ticket for one load, taken when it starts; a later ticket supersedes it.</summary>
    public long BeginLoad()
    {
        lock (gate)
            return ++issued;
    }

    /// <summary>Applies a load's rows unless a newer load was already applied; true when applied.</summary>
    public bool CompleteLoad(long ticket, RscUserId? account, IReadOnlyList<HumanLookRow> latest)
    {
        ArgumentNullException.ThrowIfNull(latest);
        lock (gate)
        {
            if (ticket <= applied || ticket > issued)
                return false;
            applied = ticket;
            rows = latest.ToArray();
            loadedFor = account;
            return true;
        }
    }

    /// <summary>True when the applied rows were loaded for <paramref name="self"/> (a valid signed-in id).</summary>
    public bool IsLoadedFor(RscUserId? self)
    {
        lock (gate)
            return self is { IsValid: true } me && loadedFor == me;
    }

    /// <summary>Owned strictly by the current signed-in id.</summary>
    public static bool IsOwnedBy(HumanLookRow row, RscUserId? self) =>
        row is not null && self is { IsValid: true } me && row.Bundle.Owner == me.Value;

    /// <summary>Only an own (by the current id), published human look may be placed in Actors; the server checks again.</summary>
    public static bool CanUseInActors(HumanLookRow row, RscUserId? self) =>
        row is not null && row.IsHumanLook && row.Bundle.Published && IsOwnedBy(row, self);

    /// <summary>The looks offered in Actors for <paramref name="self"/> now: none when the rows were loaded for another account.</summary>
    public IReadOnlyList<HumanLookRow> Usable(RscUserId? self)
    {
        lock (gate)
            return self is { IsValid: true } me && loadedFor == me ? rows.Where(row => CanUseInActors(row, me)).ToArray() : [];
    }

    /// <summary>The chosen look while it is still offered for <paramref name="self"/>; otherwise null.</summary>
    public HumanLookRow? Chosen(RscUserId? self)
    {
        lock (gate)
            return chosen is { } id && self is { IsValid: true } me && loadedFor == me
                ? rows.FirstOrDefault(row => row.Bundle.BundleId == id && CanUseInActors(row, me))
                : null;
    }

    public void Choose(ContentHash? bundleId)
    {
        lock (gate)
            chosen = bundleId;
    }

    /// <summary>The row's display name: its catalogue name, or "(unnamed)" and the start of its id.</summary>
    public static string Name(HumanLookRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.Bundle.Name.Length > 0 ? row.Bundle.Name : "(unnamed) " + row.Bundle.BundleId.Value[..12];
    }

    /// <summary>A human row's name in Actors: the look's name when this client knows it, otherwise the bundle's short id.</summary>
    public string NameOf(string bundleId)
    {
        ArgumentNullException.ThrowIfNull(bundleId);
        lock (gate)
        {
            var row = rows.FirstOrDefault(candidate => candidate.Bundle.BundleId.Value == bundleId);
            return row is not null ? Name(row) : "Human look " + (bundleId.Length >= 8 ? bundleId[..8] : bundleId);
        }
    }
}
