using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Human actors in the normal workflow, minus the game. The catalogue
/// operations against the in-memory appearance service (each one request
/// kind; Upload never publishes; identical content keeps its metadata; a 409
/// is shown as its reason, with no retry), the Upload entry gate, the
/// manifest classification, the coexistence checks, the host's status
/// snapshot and notices, the human gizmo and the typed draft. Synthetic data
/// only: no game, no IPC, no owner data.
/// </summary>
public sealed class HumanActorsIntegrationTests : IDisposable
{
    private static readonly RscUserId PlayerA = new("player-a");
    private static readonly RscUserId PlayerB = new("player-b");
    private readonly List<string> folders = [];

    public void Dispose()
    {
        foreach (var folder in folders)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private string Folder(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "rsc-i1", Guid.NewGuid().ToString("N"), name);
        Directory.CreateDirectory(path);
        folders.Add(Path.GetDirectoryName(path)!);
        return path;
    }

    private sealed record Owner(HumanCatalogueStore Store, HumanSharedPackage Package, AppearanceBlobCache Cache, AppearanceTransferClient Transfer) : IDisposable
    {
        public void Dispose() => Transfer.Dispose();
    }

    private Owner NewOwner(FakeAppearanceService service)
    {
        var fixture = HumanCatalogueFixture.Create(swap: false);
        folders.Add(fixture.Folder);
        var store = new HumanCatalogueStore(fixture.Root);
        var entry = store.FindEntry(HumanCatalogueFixture.Label, out var unknown) ?? throw new InvalidOperationException(unknown);
        var package = HumanSharedPackageBuilder.Build(entry, PlayerA, withProfile: false, HumanCatalogueFixture.Versions, out var refusal)
            ?? throw new InvalidOperationException(refusal);
        var cache = new AppearanceBlobCache(Folder("a-cache"));
        return new(store, package, cache, new AppearanceTransferClient(() => service.Settings(PlayerA.Value), cache, null, service));
    }

    private static Task<HumanLookUploadOutcome> Upload(Owner owner) =>
        HumanLookCatalogue.UploadAsync(owner.Package, HumanCatalogueFixture.Label, PlayerA, owner.Store, owner.Cache, owner.Transfer, CancellationToken.None);

    private static async Task<AppearanceBundleSummary> Listed(Owner owner)
    {
        var list = await owner.Transfer.ListBundlesAsync();
        return Assert.Single(list.Bundles, bundle => bundle.BundleId == owner.Package.Manifest.BundleId);
    }

    private static IReadOnlyList<string> EditMembers(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.EnumerateObject().Select(property => $"{property.Name}={property.Value}").ToArray();
    }

    private static bool IsDelete(string request) => request.StartsWith("DELETE ", StringComparison.Ordinal);

    [Theory]
    [InlineData(ServerConnectionState.Disabled)]
    [InlineData(ServerConnectionState.NotConfigured)]
    [InlineData(ServerConnectionState.WaitingForDependencies)]
    [InlineData(ServerConnectionState.Connecting)]
    [InlineData(ServerConnectionState.Syncing)]
    [InlineData(ServerConnectionState.SignInRefused)]
    [InlineData(ServerConnectionState.Unreachable)]
    [InlineData(ServerConnectionState.Stopped)]
    public void UploadEntryIsRefusedUntilSyncReady(ServerConnectionState state)
    {
        Assert.Equal(HumanUploadGate.NotSyncReady, HumanUploadGate.Refusal(state, PlayerA));
    }

    [Fact]
    public void UploadEntryNeedsASignedInAccountAtSyncReady()
    {
        Assert.Null(HumanUploadGate.Refusal(ServerConnectionState.SyncReady, PlayerA));
        Assert.Equal(HumanUploadGate.NotSignedIn, HumanUploadGate.Refusal(ServerConnectionState.SyncReady, null));
        Assert.Equal(HumanUploadGate.NotSignedIn, HumanUploadGate.Refusal(ServerConnectionState.SyncReady, new RscUserId(string.Empty)));
    }

    [Fact]
    public void UploadIsAStepOfItsOwnThatNamesAnEntry()
    {
        Assert.Equal(HumanSharedStep.Upload, HumanSharedCommand.TryParse("upload Rsc One CP with-customize+", out var label, out var withProfile));
        Assert.Equal(("Rsc One CP", true), (label, withProfile));
        Assert.Equal(HumanSharedStep.Upload, HumanSharedCommand.TryParse("upload Rsc One", out label, out withProfile));
        Assert.Equal(("Rsc One", false), (label, withProfile));
        Assert.Equal(HumanSharedStep.None, HumanSharedCommand.TryParse("upload", out _, out _));
        Assert.Equal(HumanSharedStep.None, HumanSharedCommand.TryParse("upload ", out _, out _));
    }

    [Fact]
    public async Task UploadCommitsAPrivateNamedBundleAndNeverPublishesOrDeletes()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);

        var outcome = await Upload(owner);

        Assert.Equal(HumanLookUploadStatus.Uploaded, outcome.Status);
        Assert.Equal(owner.Package.Manifest.BundleId, outcome.BundleId);
        Assert.Contains("private until you publish it", outcome.Line, StringComparison.Ordinal);
        var listed = await Listed(owner);
        Assert.False(listed.Published);
        Assert.Equal(HumanCatalogueFixture.Label, listed.Name);
        // Exactly one edit: the name. No publication member, and no delete.
        var edit = Assert.Single(service.Edits);
        Assert.Equal(new[] { $"name={HumanCatalogueFixture.Label}" }, EditMembers(edit.Body));
        Assert.DoesNotContain(service.RequestsOf(PlayerA.Value), IsDelete);
        // Every temporary member file and store hold was released.
        Assert.Equal(0, owner.Cache.Usage.InUseEntries);
        Assert.True(!Directory.Exists(owner.Cache.TemporaryDirectory) || !Directory.EnumerateFiles(owner.Cache.TemporaryDirectory).Any(),
            "a temporary member file was left behind");
    }

    [Fact]
    public async Task UploadingIdenticalNamedContentKeepsItsPublicationAndMetadataAndSendsNoEdit()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        Assert.Equal(HumanLookUploadStatus.Uploaded, (await Upload(owner)).Status);
        var id = owner.Package.Manifest.BundleId;
        Assert.True((await HumanLookCatalogue.PublishAsync(owner.Transfer, id, CancellationToken.None)).Succeeded);
        Assert.True((await owner.Transfer.UpdateBundleAsync(id, new AppearanceBundleEdit(Description: "kept", Folder: "kept too"))).Succeeded);
        var before = await Listed(owner);
        service.ClearRequests();

        var again = await Upload(owner);

        Assert.Equal(HumanLookUploadStatus.AlreadyExisted, again.Status);
        Assert.Contains("nothing was changed", again.Line, StringComparison.Ordinal);
        Assert.Empty(service.Edits);
        Assert.DoesNotContain(service.RequestsOf(PlayerA.Value), IsDelete);
        var after = await Listed(owner);
        Assert.Equal((before.Published, before.Name, before.Description, before.Folder), (after.Published, after.Name, after.Description, after.Folder));
        Assert.True(after.Published);
    }

    [Fact]
    public async Task AFolderMoveSendsOnlyTheFolderAndKeepsTheNameDescriptionPublicationAndBundle()
    {
        // Appearances UI Move is one owner edit of the folder only; an empty folder clears it.
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        Assert.Equal(HumanLookUploadStatus.Uploaded, (await Upload(owner)).Status);
        var id = owner.Package.Manifest.BundleId;
        Assert.True((await HumanLookCatalogue.PublishAsync(owner.Transfer, id, CancellationToken.None)).Succeeded);
        Assert.True((await owner.Transfer.UpdateBundleAsync(id, new AppearanceBundleEdit(Description: "kept"))).Succeeded);
        var before = await Listed(owner);
        service.ClearRequests();

        Assert.True((await owner.Transfer.UpdateBundleAsync(id, new AppearanceBundleEdit(Folder: "Party Looks"))).Succeeded);
        var moved = await Listed(owner);
        Assert.True((await owner.Transfer.UpdateBundleAsync(id, new AppearanceBundleEdit(Folder: string.Empty))).Succeeded);
        var cleared = await Listed(owner);

        Assert.Equal(new[] { new[] { "folder=Party Looks" }, new[] { "folder=" } },
            service.Edits.Select(edit => EditMembers(edit.Body).ToArray()).ToArray());
        Assert.Equal("Party Looks", moved.Folder);
        Assert.Equal(string.Empty, cleared.Folder);
        foreach (var after in new[] { moved, cleared })
            Assert.Equal((before.BundleId, before.Published, before.Name, before.Description),
                (after.BundleId, after.Published, after.Name, after.Description));
        Assert.True(cleared.Published);
        Assert.DoesNotContain(service.RequestsOf(PlayerA.Value), IsDelete);
    }

    [Fact]
    public async Task AnOwnUnnamedIdenticalBundleIsGivenOnlyTheName()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        // The first upload's name edit fails (its answer lost): the bundle stays unnamed and private.
        var failNames = true;
        service.Intercept = (request, _) => failNames && request.Method == HttpMethod.Patch
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))
            : null;
        Assert.Equal(HumanLookUploadStatus.UploadedUnnamed, (await Upload(owner)).Status);
        failNames = false;
        Assert.Equal(string.Empty, (await Listed(owner)).Name);
        service.ClearRequests();

        var again = await Upload(owner);

        Assert.Equal(HumanLookUploadStatus.AlreadyExistedNamed, again.Status);
        var edit = Assert.Single(service.Edits);
        Assert.Equal(new[] { $"name={HumanCatalogueFixture.Label}" }, EditMembers(edit.Body));
        var listed = await Listed(owner);
        Assert.Equal(HumanCatalogueFixture.Label, listed.Name);
        Assert.False(listed.Published);
    }

    [Fact]
    public async Task PublishUnpublishAndDeleteAreEachOneRequestKind()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        Assert.Equal(HumanLookUploadStatus.Uploaded, (await Upload(owner)).Status);
        var id = owner.Package.Manifest.BundleId;

        service.ClearRequests();
        Assert.True((await HumanLookCatalogue.PublishAsync(owner.Transfer, id, CancellationToken.None)).Succeeded);
        Assert.Equal(new[] { "published=True" }, EditMembers(Assert.Single(service.Edits).Body));
        Assert.Equal(new[] { $"PATCH bundles/{id.Value}" }, service.RequestsOf(PlayerA.Value));
        Assert.True((await Listed(owner)).Published);

        service.ClearRequests();
        Assert.True((await HumanLookCatalogue.UnpublishAsync(owner.Transfer, id, CancellationToken.None)).Succeeded);
        Assert.Equal(new[] { "published=False" }, EditMembers(Assert.Single(service.Edits).Body));
        Assert.Equal(new[] { $"PATCH bundles/{id.Value}" }, service.RequestsOf(PlayerA.Value));
        // Unpublish keeps the look: still listed, private.
        Assert.False((await Listed(owner)).Published);

        service.ClearRequests();
        Assert.True((await HumanLookCatalogue.DeleteAsync(owner.Transfer, id, CancellationToken.None)).Succeeded);
        Assert.Empty(service.Edits);
        Assert.Equal(new[] { $"DELETE bundles/{id.Value}" }, service.RequestsOf(PlayerA.Value));
        Assert.DoesNotContain((await owner.Transfer.ListBundlesAsync()).Bundles, bundle => bundle.BundleId == id);
    }

    [Fact]
    public async Task A409OnUnpublishOrDeleteIsShownAsTheReasonAndNotRetried()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        Assert.Equal(HumanLookUploadStatus.Uploaded, (await Upload(owner)).Status);
        var id = owner.Package.Manifest.BundleId;
        Assert.True((await HumanLookCatalogue.PublishAsync(owner.Transfer, id, CancellationToken.None)).Succeeded);
        service.SetReferenced(id, held: true);

        service.ClearRequests();
        var unpublished = await HumanLookCatalogue.UnpublishAsync(owner.Transfer, id, CancellationToken.None);
        Assert.Equal(AppearanceTransferStatus.StillReferenced, unpublished.Status);
        Assert.Equal(HumanLookCatalogue.StillReferenced, HumanLookCatalogue.Outcome(unpublished, "Unpublished."));
        Assert.Single(service.RequestsOf(PlayerA.Value));

        service.ClearRequests();
        var deleted = await HumanLookCatalogue.DeleteAsync(owner.Transfer, id, CancellationToken.None);
        Assert.Equal(AppearanceTransferStatus.StillReferenced, deleted.Status);
        Assert.Equal(HumanLookCatalogue.StillReferenced, HumanLookCatalogue.Outcome(deleted, "Deleted."));
        Assert.Single(service.RequestsOf(PlayerA.Value));

        // Nothing changed: still published, still listed.
        Assert.True((await Listed(owner)).Published);
        Assert.Equal("Published.", HumanLookCatalogue.Outcome(new AppearanceTransferResult(AppearanceTransferStatus.Succeeded), "Published."));
    }

    [Fact]
    public async Task RowsAreClassifiedByTheirManifestAndOnlyOwnPublishedHumanLooksGoToActors()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        Assert.Equal(HumanLookUploadStatus.Uploaded, (await Upload(owner)).Status);
        var id = owner.Package.Manifest.BundleId;

        var (result, rows) = await HumanLookCatalogue.LoadAsync(owner.Transfer, PlayerA, CancellationToken.None);
        Assert.True(result.Succeeded);
        var row = Assert.Single(rows);
        Assert.True(row.IsHumanLook);
        Assert.True(row.IsOwn);
        // Private: not yet offered in Actors.
        Assert.False(row.CanUseInActors);

        Assert.True((await HumanLookCatalogue.PublishAsync(owner.Transfer, id, CancellationToken.None)).Succeeded);
        (_, rows) = await HumanLookCatalogue.LoadAsync(owner.Transfer, PlayerA, CancellationToken.None);
        Assert.True(Assert.Single(rows).CanUseInActors);

        // Another member sees the published look: a human look, never offered for Actors.
        var cache = new AppearanceBlobCache(Folder("b-cache"));
        using var b = new AppearanceTransferClient(() => service.Settings(PlayerB.Value), cache, null, service);
        var (seen, others) = await HumanLookCatalogue.LoadAsync(b, PlayerB, CancellationToken.None);
        Assert.True(seen.Succeeded);
        var other = Assert.Single(others);
        Assert.True(other.IsHumanLook);
        Assert.False(other.IsOwn);
        Assert.False(other.CanUseInActors);
    }

    [Fact]
    public void AnUnreadOrNonHumanManifestIsNeverAHumanLook()
    {
        var bundle = new AppearanceBundleSummary(ContentHash.Of(Encoding.UTF8.GetBytes("i1")), PlayerA.Value, 1, 1, DateTimeOffset.UnixEpoch,
            true, "look", string.Empty, string.Empty);
        foreach (int? format in new int?[] { null, AppearanceLimits.FirstFormatVersion, AppearanceLimits.SkeletonGroupFormatVersion })
        {
            var row = new HumanLookRow(bundle, format, IsOwn: true);
            Assert.False(row.IsHumanLook);
            Assert.False(row.CanUseInActors);
        }
        Assert.True(new HumanLookRow(bundle, AppearanceLimits.HumanPackageFormatVersion, IsOwn: true).CanUseInActors);
        Assert.False(new HumanLookRow(bundle, AppearanceLimits.HumanPackageFormatVersion, IsOwn: false).CanUseInActors);
        Assert.False(new HumanLookRow(bundle with { Published = false }, AppearanceLimits.HumanPackageFormatVersion, IsOwn: true).CanUseInActors);
        // Classify: owned strictly by the stable id.
        Assert.True(HumanLookCatalogue.Classify(bundle, null, PlayerA).IsOwn);
        Assert.False(HumanLookCatalogue.Classify(bundle, null, PlayerB).IsOwn);
        Assert.False(HumanLookCatalogue.Classify(bundle, null, null).IsOwn);
    }

    [Theory]
    [InlineData(0, 0, null)]
    [InlineData(0, 1, null)]
    [InlineData(0, 19, null)]
    [InlineData(0, 20, HumanCoexistence.SceneFull)]
    [InlineData(0, 21, HumanCoexistence.SceneFull)]
    [InlineData(1, 0, null)] // A second human is no longer refused
    [InlineData(1, 18, null)]
    [InlineData(19, 0, null)] // the 20th actor may be a human
    [InlineData(10, 9, null)]
    [InlineData(1, 19, HumanCoexistence.SceneFull)]
    [InlineData(20, 0, HumanCoexistence.SceneFull)] // the 21st place is refused, whatever the mix
    [InlineData(10, 10, HumanCoexistence.SceneFull)]
    public void AHumanPlaceIsRefusedOnlyForAFullSceneInAnyMix(int humans, int creatures, string? expected)
    {
        Assert.Equal(expected, HumanCoexistence.HumanPlaceRefusal(humans, creatures));
    }

    [Theory]
    [InlineData(0, 0, null)]
    [InlineData(0, 20, null)] // no human here: the existing rules decide, as before
    [InlineData(1, 0, null)]
    [InlineData(1, 18, null)]
    [InlineData(1, 19, HumanCoexistence.SceneFull)]
    [InlineData(1, 20, HumanCoexistence.SceneFull)]
    [InlineData(19, 0, null)]
    [InlineData(20, 0, HumanCoexistence.SceneFull)]
    [InlineData(5, 15, HumanCoexistence.SceneFull)]
    public void ACreaturePlaceBesideAHumanIsRefusedOnlyWhenTheSharedLimitIsFull(int humans, int creatures, string? expected)
    {
        Assert.Equal(expected, HumanCoexistence.CreaturePlaceRefusal(humans, creatures));
    }

    [Theory]
    [InlineData(HumanCoexistence.HumanTracking.None, false, 0, 0, 0)] // confirmed cleanup: the place is free
    [InlineData(HumanCoexistence.HumanTracking.Pending, false, 0, 0, 1)] // followed: fetching or preparing, its allocation pending
    [InlineData(HumanCoexistence.HumanTracking.None, true, 0, 0, 1)] // prepared, not yet spawned
    [InlineData(HumanCoexistence.HumanTracking.Pending, true, 0, 0, 1)]
    [InlineData(HumanCoexistence.HumanTracking.Started, false, 1, 0, 1)] // spawned and held by the baseline in any phase
    [InlineData(HumanCoexistence.HumanTracking.None, false, 1, 0, 1)]
    [InlineData(HumanCoexistence.HumanTracking.None, false, 0, 1, 1)] // gone, but its deletion was not confirmed (or it is residue): still reserved
    [InlineData(HumanCoexistence.HumanTracking.Started, false, 0, 1, 1)] // the same failed actor while still tracked: counted once, not twice
    [InlineData(HumanCoexistence.HumanTracking.Started, false, 0, 0, 0)] // spawned, then confirmed deleted before the record clears
    [InlineData(HumanCoexistence.HumanTracking.Pending, false, 0, 1, 2)] // a new human pending beside an unresolved object
    [InlineData(HumanCoexistence.HumanTracking.None, false, 0, -1, 0)]
    [InlineData(HumanCoexistence.HumanTracking.None, false, 0, int.MaxValue, 20)]
    public void AHumanHoldsOnePlaceFromTheMomentItIsFollowedAndUnresolvedObjectsKeepTheirs(
        HumanCoexistence.HumanTracking tracking, bool prepared, int baselineLive, int unresolved, int expected)
    {
        Assert.Equal(expected, HumanCoexistence.HumanPlaces(tracking, prepared, baselineLive, unresolved));
    }

    [Theory]
    [InlineData(false, false, HumanCoexistence.HumanTracking.None)]
    [InlineData(false, true, HumanCoexistence.HumanTracking.None)]
    [InlineData(true, false, HumanCoexistence.HumanTracking.Pending)]
    [InlineData(true, true, HumanCoexistence.HumanTracking.Started)]
    public void TheTrackingStateIsPendingOnlyUntilTheHumanIsSpawned(bool followed, bool started, HumanCoexistence.HumanTracking expected)
    {
        Assert.Equal(expected, HumanCoexistence.TrackingOf(followed, started));
    }

    [Theory]
    [InlineData(1, 0, true)] // confirmed removal
    [InlineData(2, 1, true)]
    [InlineData(1, 1, false)] // drawn -> unconfirmed deletion: nothing is announced
    [InlineData(0, 1, false)]
    [InlineData(0, 0, false)]
    public void ACreatureIsRetriedOnlyWhenTheHumanPlacesActuallyDrop(int before, int now, bool expected)
    {
        Assert.Equal(expected, HumanCoexistence.PlacesFreed(before, now));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)] // a followed or drawn human keeps its place and is never re-checked
    [InlineData(false, true, false)]
    public void OnlyAHumanNotYetFollowedIsCheckedForAPlace(bool hasTarget, bool followed, bool expected)
    {
        Assert.Equal(expected, HumanCoexistence.NeedsAdmission(hasTarget, followed));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(19, null)] // nineteen creatures: the human takes the twentieth place
    [InlineData(20, HumanCoexistence.SceneFull)]
    [InlineData(21, HumanCoexistence.SceneFull)]
    [InlineData(-1, HumanCoexistence.SceneFull)]
    public void ANewHumanWaitsOnlyWhileCreaturesHoldEveryPlace(int creaturePlaces, string? expected)
    {
        Assert.Equal(expected, HumanCoexistence.HumanAdmissionRefusal(creaturePlaces));
    }

    [Theory]
    [InlineData(19, 0, null)]
    [InlineData(19, 1, HumanCoexistence.SceneFull)] // the human host's own place or unresolved object holds the twentieth place
    [InlineData(18, 1, null)]
    [InlineData(0, 19, null)] // Nineteen humans admitted, the twentieth may follow
    [InlineData(0, 20, HumanCoexistence.SceneFull)] // twenty humans: the 21st waits
    [InlineData(10, 10, HumanCoexistence.SceneFull)]
    [InlineData(0, -1, HumanCoexistence.SceneFull)]
    [InlineData(int.MaxValue, int.MaxValue, HumanCoexistence.SceneFull)]
    public void ANewHumanCountsEveryHumanPlaceOfItsHost(int creaturePlaces, int humanPlaces, string? expected)
    {
        Assert.Equal(expected, HumanCoexistence.HumanAdmissionRefusal(creaturePlaces, humanPlaces));
    }

    [Fact]
    public void TheLedgerSumsEachPipelinesOwnPlacesUpToTheLimit()
    {
        // Each pipeline counts one place from admission (pending, prepared or held) plus its own unresolved objects.
        var pipelines = new[]
        {
            new HumanPipelinePlaces(HumanCoexistence.HumanTracking.Pending, false, 0, 0), // fetching
            new HumanPipelinePlaces(HumanCoexistence.HumanTracking.Pending, true, 0, 0), // prepared
            new HumanPipelinePlaces(HumanCoexistence.HumanTracking.Started, false, 1, 0), // drawn
            new HumanPipelinePlaces(HumanCoexistence.HumanTracking.None, false, 0, 1), // gone, deletion unconfirmed: still reserved
            new HumanPipelinePlaces(HumanCoexistence.HumanTracking.Started, false, 0, 0), // confirmed deletion: freed
        };
        Assert.Equal(4, HumanCoexistence.HumanPlaces(pipelines));
        Assert.Equal(0, HumanCoexistence.HumanPlaces([]));
        var twenty = Enumerable.Repeat(new HumanPipelinePlaces(HumanCoexistence.HumanTracking.Started, false, 1, 0), 20).ToArray();
        Assert.Equal(20, HumanCoexistence.HumanPlaces(twenty));
        Assert.Equal(HumanCoexistence.SceneFull, HumanCoexistence.HumanAdmissionRefusal(0, HumanCoexistence.HumanPlaces(twenty)));
        Assert.Equal(20, HumanCoexistence.HumanPlaces(twenty.Append(new(HumanCoexistence.HumanTracking.None, false, 0, int.MaxValue))));
    }

    [Fact]
    public void TheFullSceneTextIsTheExistingActorLimitText()
    {
        Assert.Equal(ActorLocalObjectHost.LimitReason, HumanCoexistence.SceneFull);
        Assert.Equal(20, ActorCapacityPolicy.ActiveMaximumActorsPerScene);
    }

    private static HumanActorState Human(RscUserId owner, RscSceneId? scene, float yaw = 0f, int revision = 1, Guid? id = null) =>
        new(new RscObjectId(id ?? Guid.NewGuid()), new ObjectRevision(revision), owner, scene, new string('a', 64), new Vector3State(1, 2, 3), yaw, HumanWeaponVisibility.Hidden);

    [Fact]
    public void TheScenesHumansFollowTheHostsSceneRuleAndOwnershipIsByStableId()
    {
        var here = TestLocations.Default;
        var scene = LocationScenes.SceneFor(here)!.Value;
        var mine = Human(PlayerA, scene, id: new Guid("00000000-0000-0000-0000-000000000002"));
        var theirs = Human(PlayerB, scene, id: new Guid("00000000-0000-0000-0000-000000000001"));
        var elsewhere = Human(PlayerA, TestLocations.NewScene());
        var view = new HumanActorDesiredView(null, 3, [mine, theirs, elsewhere]);

        Assert.Equal(new[] { theirs, mine }, HumanActorsHere.In(view, here));
        Assert.Empty(HumanActorsHere.In(view, null));
        Assert.True(HumanActorsHere.IsEditableBy(mine, PlayerA));
        Assert.False(HumanActorsHere.IsEditableBy(theirs, PlayerA));
        Assert.False(HumanActorsHere.IsEditableBy(mine, null));
        // No name annotation for humans: the owner is always shown by id.
        Assert.Equal(PlayerB.Value, HumanActorsHere.OwnerLabel(theirs));
    }

    private static readonly RscObjectId First = new(new Guid("00000000-0000-0000-0000-00000000000a"));
    private static readonly RscObjectId Second = new(new Guid("00000000-0000-0000-0000-00000000000b"));

    private static HumanHostStatusInputs Inputs(
        string? exit = null, RscObjectId? target = null, RscObjectId? followed = null, bool started = false,
        HumanActorPhase phase = HumanActorPhase.None, Dictionary<RscObjectId, string>? refused = null,
        Dictionary<RscObjectId, string>? removed = null, string? stop = null, bool cleanup = false) =>
        new([First, Second], exit, target, followed, started, phase, refused ?? [], removed ?? [], stop, cleanup);

    [Fact]
    public void EachHostStateMapsToItsStatusAndNotice()
    {
        var preparing = HumanHostStatus.Build(Inputs(target: First, followed: First)).Find(First)!;
        Assert.Equal(HumanHostStatusKind.Preparing, preparing.Kind);
        Assert.StartsWith("Preparing:", HumanHostStatus.Notice(preparing), StringComparison.Ordinal);

        foreach (var phase in new[] { HumanActorPhase.WaitingForReady, HumanActorPhase.AssigningBeforeDraw, HumanActorPhase.Dressing,
                     HumanActorPhase.Settling, HumanActorPhase.Reconfirming })
        {
            var confirming = HumanHostStatus.Build(Inputs(target: First, followed: First, started: true, phase: phase)).Find(First)!;
            Assert.Equal(HumanHostStatusKind.Confirming, confirming.Kind);
            Assert.StartsWith("Spawning and confirming", HumanHostStatus.Notice(confirming), StringComparison.Ordinal);
        }

        var visible = HumanHostStatus.Build(Inputs(target: First, followed: First, started: true, phase: HumanActorPhase.Visible));
        Assert.Equal(HumanHostStatusKind.Visible, visible.Find(First)!.Kind);
        Assert.Equal("Visible on this client.", HumanHostStatus.Notice(visible.Find(First)));
        // The single-pipeline inputs (no pipeline map) keep their report: the other waits, with the host's reason.
        Assert.Equal(new HumanHostObjectStatus(Second, HumanHostStatusKind.Waiting, HumanHostStatus.AnotherFirst), visible.Find(Second));

        // A STOP latched on the drawn human is reported at once (before the next tick ends it).
        var latchedNow = HumanHostStatus.Build(Inputs(target: First, followed: First, started: true, phase: HumanActorPhase.Settling, stop: "S5 (phase 2)"))
            .Find(First)!;
        Assert.Equal(new HumanHostObjectStatus(First, HumanHostStatusKind.Stopped, "S5 (phase 2)"), latchedNow);

        var stopped = HumanHostStatus.Build(Inputs(target: First, refused: new() { [First] = "stopped at S3 (phase 1)" }, stop: "S3 (phase 1)")).Find(First)!;
        Assert.Equal(HumanHostStatusKind.Stopped, stopped.Kind);
        Assert.Equal("Stopped: S3 (phase 1). Nothing is retried until unload; copy the test report.", HumanHostStatus.Notice(stopped));

        // A latched STOP or retained holds block new humans. Report the refusal as "Not drawn",
        // include the reason and leave the queue unchanged.
        var latched = HumanHostStatus.Build(Inputs(target: First, refused: new() { [First] = "an earlier step stopped; nothing is retried until unload" }))
            .Find(First)!;
        Assert.Equal(HumanHostStatusKind.Waiting, latched.Kind);
        Assert.True(latched.Refused);
        Assert.Null(latched.Queue);
        Assert.Equal("Not drawn: an earlier step stopped; nothing is retried until unload.", HumanHostStatus.Notice(latched));

        var gpose = HumanHostStatus.Build(Inputs(exit: "GPose is active")).Find(First)!;
        Assert.Equal("Waiting: GPose is active.", HumanHostStatus.Notice(gpose));

        var removed = HumanHostStatus.Build(Inputs(exit: "another RSC actor or puppet is in the scene",
            removed: new() { [First] = "another RSC actor or puppet is in the scene" })).Find(First)!;
        Assert.Equal(HumanHostStatusKind.Removed, removed.Kind);
        Assert.Equal("Removed by this client's scene check: another RSC actor or puppet is in the scene.", HumanHostStatus.Notice(removed));

        Assert.Equal("Waiting: " + HumanHostStatus.CleanupFinishing + ".", HumanHostStatus.Notice(HumanHostStatus.Build(Inputs(target: First, cleanup: true)).Find(First)));
        Assert.Equal("Waiting: " + HumanHostStatus.AboutToPrepare + ".", HumanHostStatus.Notice(HumanHostStatus.Build(Inputs(target: First)).Find(First)));
    }

    [Fact]
    public void AVisibleHumanStaysVisibleUntilTheHostItselfReportsOtherwise()
    {
        // A creature in the desired snapshot that is not drawn yet changes none of the host's inputs: no scene exit yet.
        var visible = HumanHostStatus.Build(Inputs(target: First, followed: First, started: true, phase: HumanActorPhase.Visible));
        Assert.Equal(HumanHostStatusKind.Visible, visible.Find(First)!.Kind);
        // Absent from the snapshot: waiting for the host's status, never "not drawn".
        var unknown = new RscObjectId(Guid.NewGuid());
        Assert.Null(visible.Find(unknown));
        Assert.Equal(HumanHostStatus.NoStatus, HumanHostStatus.Notice(visible.Find(unknown)));
        Assert.DoesNotContain("not drawn", HumanHostStatus.Notice(null), StringComparison.OrdinalIgnoreCase);
        // The same state builds an equal snapshot (published only on a change).
        Assert.True(visible.Same(HumanHostStatus.Build(Inputs(target: First, followed: First, started: true, phase: HumanActorPhase.Visible))));
        Assert.False(visible.Same(HumanHostStatus.Build(Inputs(target: First, followed: First, started: true, phase: HumanActorPhase.Settling))));
        Assert.Empty(HumanHostStatusSnapshot.Empty.Objects);
    }

    // ---- The place block (no create while the host cannot draw a human) --

    public static TheoryData<string?, string?, int, string, string> LastingConditions() => new()
    {
        { "spawn and capture are refused until the game restarts", null, 0, HumanPlaceGuard.AfterLoadRefusal, HumanPlaceGuard.LoadRefusalTail },
        { null, "stopped at phase 1: a resource was not confirmed", 0, HumanPlaceGuard.AfterStop, HumanPlaceGuard.StopTail },
        { null, null, 2, HumanPlaceGuard.WhileHeld, HumanPlaceGuard.HeldTail },
    };

    [Theory]
    [MemberData(nameof(LastingConditions))]
    public async Task APlaceIsRefusedBeforeAnyCreateWhileTheHostCannotDrawAHuman(string? loadRefusal, string? stop, int retained, string prefix, string tail)
    {
        var snapshot = HumanHostStatus.Build(Inputs(stop: stop) with { LoadRefusal = loadRefusal, RetainedHolds = retained });
        var block = HumanPlaceGuard.Block(loadRefusal, snapshot);
        Assert.NotNull(block);
        Assert.StartsWith(prefix, block, StringComparison.Ordinal);
        // Each condition states its own lifetime; a load refusal never claims to end at unload.
        Assert.EndsWith(tail, block, StringComparison.Ordinal);
        if (loadRefusal is not null)
            Assert.DoesNotContain("until the plugin is unloaded", block, StringComparison.Ordinal);
        Assert.Equal(snapshot.PlaceBlock, block);
        var creates = 0;
        var result = await HumanPlaceGuard.PlaceAsync(block, () =>
        {
            creates++;
            return Task.FromResult(new ServerCommandResult(ServerCommandStatus.Completed));
        });
        // No create was sent; the cached reason is what the player sees.
        Assert.Equal(0, creates);
        Assert.False(result.Completed);
        Assert.Equal(ServerCommandStatus.Invalid, result.Status);
        Assert.Equal(block, result.Describe());
    }

    [Fact]
    public async Task APlaceWithNoLastingConditionSendsExactlyOneCreate()
    {
        var snapshot = HumanHostStatus.Build(Inputs(target: First));
        Assert.Null(snapshot.PlaceBlock);
        Assert.Null(HumanPlaceGuard.Block(null, snapshot));
        var creates = 0;
        var result = await HumanPlaceGuard.PlaceAsync(HumanPlaceGuard.Block(null, snapshot), () =>
        {
            creates++;
            return Task.FromResult(new ServerCommandResult(ServerCommandStatus.Rejected));
        });
        Assert.Equal(1, creates);
        Assert.Equal(ServerCommandStatus.Rejected, result.Status);
    }

    [Fact]
    public void ALoadRefusalBlocksBeforeTheFirstSnapshotAndComesFirst()
    {
        Assert.StartsWith(HumanPlaceGuard.AfterLoadRefusal, HumanPlaceGuard.Block("journal", HumanHostStatusSnapshot.Empty), StringComparison.Ordinal);
        Assert.StartsWith(HumanPlaceGuard.AfterLoadRefusal, HumanPlaceGuard.Block("journal", null), StringComparison.Ordinal);
        Assert.Null(HumanPlaceGuard.Block(null, HumanHostStatusSnapshot.Empty));
        Assert.Null(HumanPlaceGuard.Block(null, null));
        // All three at once: the load refusal is named (it never clears), then the STOP, then the holds.
        Assert.StartsWith(HumanPlaceGuard.AfterLoadRefusal, HumanPlaceGuard.Reason("journal", "stopped", 1), StringComparison.Ordinal);
        Assert.StartsWith(HumanPlaceGuard.AfterStop, HumanPlaceGuard.Reason(null, "stopped", 1), StringComparison.Ordinal);
        Assert.Null(HumanPlaceGuard.Reason(string.Empty, string.Empty, 0));
    }

    [Fact]
    public void TheSnapshotCarriesTheBlockAndTheScenesLooksAndChangesWithThem()
    {
        var lookId = ContentHash.Of(Encoding.UTF8.GetBytes("look"));
        var look = lookId.Value;
        var other = ContentHash.Of(Encoding.UTF8.GetBytes("other")).Value;
        var plain = HumanHostStatus.Build(Inputs(target: First));
        var withLooks = HumanHostStatus.Build(Inputs(target: First) with { BundlesHere = [other, look, look.ToUpperInvariant()] });
        Assert.Equal(new[] { look, other }.Order(StringComparer.Ordinal), withLooks.Looks);
        Assert.True(withLooks.UsedHere(lookId));
        Assert.False(plain.UsedHere(lookId));
        Assert.Empty(HumanHostStatusSnapshot.Empty.Looks);
        Assert.False(plain.Same(withLooks));
        Assert.False(plain.Same(HumanHostStatus.Build(Inputs(target: First) with { RetainedHolds = 1 })));
        Assert.True(withLooks.Same(HumanHostStatus.Build(Inputs(target: First) with { BundlesHere = [look, other] })));
    }

    // ---- Ownership by the current signed-in id, newest load only -------

    // A format-3 row as a classification left it: marked own whatever the current account is.
    private static HumanLookRow LookOf(RscUserId owner, string seed, bool published = true) =>
        new(new AppearanceBundleSummary(ContentHash.Of(Encoding.UTF8.GetBytes(seed)), owner.Value, 1, 1, DateTimeOffset.UnixEpoch,
            published, seed, string.Empty, string.Empty), AppearanceLimits.HumanPackageFormatVersion, IsOwn: true);

    [Fact]
    public void RowsLoadedForAnotherAccountAreNeverOfferedAsOwn()
    {
        var selection = new HumanLookSelection();
        var aLook = LookOf(PlayerA, "a-look");
        Assert.True(selection.CompleteLoad(selection.BeginLoad(), PlayerA, [aLook]));
        selection.Choose(aLook.Bundle.BundleId);
        Assert.Equal(new[] { aLook }, selection.Usable(PlayerA));
        Assert.Equal(aLook, selection.Chosen(PlayerA));
        // The account changed (or signed out): A's look is not B's, and nothing is offered until B's own load.
        Assert.False(selection.IsLoadedFor(PlayerB));
        Assert.Empty(selection.Usable(PlayerB));
        Assert.Null(selection.Chosen(PlayerB));
        Assert.Empty(selection.Usable(null));
        Assert.Null(selection.Chosen(null));
    }

    [Fact]
    public void AnOlderPendingLoadFinishingLateIsDropped()
    {
        var selection = new HumanLookSelection();
        var older = selection.BeginLoad();
        var newer = selection.BeginLoad();
        var bLook = LookOf(PlayerB, "b-look");
        Assert.True(selection.CompleteLoad(newer, PlayerB, [bLook]));
        // A's load started first and finishes last: it never replaces B's rows.
        Assert.False(selection.CompleteLoad(older, PlayerA, [LookOf(PlayerA, "a-look")]));
        Assert.Equal(new[] { bLook }, selection.Usable(PlayerB));
        Assert.True(selection.IsLoadedFor(PlayerB));
        // A ticket never issued is refused too.
        Assert.False(selection.CompleteLoad(newer + 5, PlayerB, []));
    }

    [Fact]
    public void OwnershipIsCheckedAgainstTheCurrentIdNotTheClassification()
    {
        // Marked own by its classification, but the bundle is B's.
        var stale = LookOf(PlayerB, "b-look");
        Assert.False(HumanLookSelection.CanUseInActors(stale, PlayerA));
        Assert.True(HumanLookSelection.CanUseInActors(stale, PlayerB));
        Assert.False(HumanLookSelection.CanUseInActors(LookOf(PlayerB, "private", published: false), PlayerB));
        Assert.False(HumanLookSelection.IsOwnedBy(stale, new RscUserId(string.Empty)));
        var selection = new HumanLookSelection();
        Assert.True(selection.CompleteLoad(selection.BeginLoad(), PlayerA, [stale]));
        Assert.Empty(selection.Usable(PlayerA));
    }

    [Theory]
    [InlineData(null, AppearanceTransferStatus.ConnectionInterrupted, false)]
    [InlineData(AppearanceUploadPhase.UploadingFiles, AppearanceTransferStatus.ConnectionInterrupted, false)]
    [InlineData(AppearanceUploadPhase.CheckingServer, AppearanceTransferStatus.ConnectionInterrupted, true)]
    [InlineData(AppearanceUploadPhase.Finishing, AppearanceTransferStatus.TimedOut, true)]
    [InlineData(AppearanceUploadPhase.Finishing, AppearanceTransferStatus.InvalidResponse, true)]
    [InlineData(AppearanceUploadPhase.Finishing, AppearanceTransferStatus.ServerError, true)]
    [InlineData(AppearanceUploadPhase.CheckingServer, AppearanceTransferStatus.StorageQuota, false)]
    [InlineData(AppearanceUploadPhase.Finishing, AppearanceTransferStatus.Refused, false)]
    [InlineData(AppearanceUploadPhase.Finishing, AppearanceTransferStatus.Succeeded, false)]
    public void ACommitMayHaveHappenedOnlyWhileOneWasInFlightWithoutADefiniteRefusal(AppearanceUploadPhase? phase, AppearanceTransferStatus status, bool uncertain)
    {
        Assert.Equal(uncertain, HumanLookCatalogue.CommitMayHaveHappened(phase, status));
        if (status == AppearanceTransferStatus.Succeeded)
            return;
        var line = HumanLookCatalogue.UploadFailed(phase, status, "abcdef12");
        Assert.Equal(uncertain, line.Contains("may or may not", StringComparison.Ordinal));
        Assert.Equal(!uncertain, line.Contains("Nothing was committed", StringComparison.Ordinal));
        if (uncertain)
            Assert.Contains("No publication edit was sent; nothing is retried or deleted", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ALostCommitAnswerIsReportedAsUncertainWithNoEditRetryOrDelete(int lostCommit)
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        var commits = 0;
        service.Intercept = (request, _) =>
            request.Method == HttpMethod.Post && FakeAppearanceService.Relative(request) == "bundles" && Interlocked.Increment(ref commits) == lostCommit
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("the answer was lost"))
                : null;

        var outcome = await Upload(owner);

        Assert.Equal(HumanLookUploadStatus.CommitUncertain, outcome.Status);
        Assert.Equal(owner.Package.Manifest.BundleId, outcome.BundleId);
        Assert.Contains("may or may not", outcome.Line, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was committed", outcome.Line, StringComparison.Ordinal);
        // No edit (no name, no publication), no delete, and the lost commit is not sent again.
        Assert.Empty(service.Edits);
        Assert.DoesNotContain(service.RequestsOf(PlayerA.Value), IsDelete);
        Assert.Equal(lostCommit, commits);
        Assert.Equal(0, owner.Cache.Usage.InUseEntries);
    }

    // ---- Upload & Publish: the existing upload, then publication, then the choice for Actors ----

    private static Task<HumanLookUploadPublishOutcome> UploadPublish(Owner owner, HumanLookSelection selection, Func<bool>? current = null) =>
        HumanLookUploadPublish.RunAsync(
            token => HumanLookCatalogue.UploadAsync(owner.Package, HumanCatalogueFixture.Label, PlayerA, owner.Store, owner.Cache, owner.Transfer, token),
            PlayerA, owner.Transfer, selection, current ?? (() => true), CancellationToken.None);

    private static bool IsPatch(string request) => request.StartsWith("PATCH ", StringComparison.Ordinal);

    private static bool IsPatchRequest(HttpRequestMessage request) => request.Method == HttpMethod.Patch;

    [Fact]
    public void UploadAndPublishIsAStepOfItsOwnBesideTheStandaloneUpload()
    {
        Assert.Equal(HumanSharedStep.UploadPublish, HumanSharedCommand.TryParse("upload-publish Rsc One CP with-customize+", out var label, out var withProfile));
        Assert.Equal(("Rsc One CP", true), (label, withProfile));
        Assert.Equal(HumanSharedStep.UploadPublish, HumanSharedCommand.TryParse("upload-publish Rsc One", out label, out withProfile));
        Assert.Equal(("Rsc One", false), (label, withProfile));
        Assert.Equal(HumanSharedStep.None, HumanSharedCommand.TryParse("upload-publish", out _, out _));
        Assert.Equal(HumanSharedStep.None, HumanSharedCommand.TryParse("upload-publish ", out _, out _));
        Assert.Equal(HumanSharedStep.Upload, HumanSharedCommand.TryParse("upload Rsc One", out label, out _));
        Assert.Equal("Rsc One", label);
    }

    [Fact]
    public async Task UploadAndPublishUploadsThenPublishesThenChoosesTheLookForActorsAndPlacesNothing()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        var selection = new HumanLookSelection();
        var id = owner.Package.Manifest.BundleId;

        var outcome = await UploadPublish(owner, selection);

        Assert.Equal(HumanLookUploadPublishStatus.Ready, outcome.Status);
        Assert.Equal(id, outcome.BundleId);
        Assert.True(outcome.PublishSent);
        Assert.StartsWith(HumanLookUploadPublish.ReadyPrefix, outcome.Line, StringComparison.Ordinal);
        Assert.Contains(HumanCatalogueFixture.Label, outcome.Line, StringComparison.Ordinal);
        Assert.Contains(id.Value[..8], outcome.Line, StringComparison.Ordinal);
        // Two edits, in order: the upload's name, then only Published: true.
        Assert.Equal(2, service.Edits.Count);
        Assert.Equal(new[] { $"name={HumanCatalogueFixture.Label}" }, EditMembers(service.Edits[0].Body));
        Assert.Equal(new[] { "published=True" }, EditMembers(service.Edits[1].Body));
        var listed = await Listed(owner);
        Assert.True(listed.Published);
        Assert.Equal(HumanCatalogueFixture.Label, listed.Name);
        // Chosen through the existing selection, for this account.
        Assert.True(selection.IsLoadedFor(PlayerA));
        Assert.Equal(id, selection.Chosen(PlayerA)?.Bundle.BundleId);
        Assert.Null(selection.Chosen(PlayerB));
        // Placement stays separate: only appearance requests were sent, and no delete.
        Assert.DoesNotContain(service.RequestsOf(PlayerA.Value), IsDelete);
        Assert.Equal(0, owner.Cache.Usage.InUseEntries);
    }

    [Fact]
    public async Task ReusedContentThatIsAlreadyPublishedIsChosenWithNoEdit()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        Assert.Equal(HumanLookUploadStatus.Uploaded, (await Upload(owner)).Status);
        var id = owner.Package.Manifest.BundleId;
        Assert.True((await HumanLookCatalogue.PublishAsync(owner.Transfer, id, CancellationToken.None)).Succeeded);
        Assert.True((await owner.Transfer.UpdateBundleAsync(id, new AppearanceBundleEdit(Description: "kept"))).Succeeded);
        var before = await Listed(owner);
        service.ClearRequests();
        var selection = new HumanLookSelection();

        var outcome = await UploadPublish(owner, selection);

        Assert.Equal(HumanLookUploadPublishStatus.Ready, outcome.Status);
        Assert.False(outcome.PublishSent);
        Assert.Contains("already published", outcome.Line, StringComparison.Ordinal);
        Assert.Empty(service.Edits);
        Assert.DoesNotContain(service.RequestsOf(PlayerA.Value), IsPatch);
        var after = await Listed(owner);
        Assert.Equal((before.Published, before.Name, before.Description, before.Folder), (after.Published, after.Name, after.Description, after.Folder));
        Assert.Equal(id, selection.Chosen(PlayerA)?.Bundle.BundleId);
    }

    [Fact]
    public async Task ReusedPrivateContentIsPublishedOnceAndASecondPressMakesNoEditOrDuplicate()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        Assert.Equal(HumanLookUploadStatus.Uploaded, (await Upload(owner)).Status);
        Assert.False((await Listed(owner)).Published);
        service.ClearRequests();
        var selection = new HumanLookSelection();

        var first = await UploadPublish(owner, selection);

        Assert.Equal(HumanLookUploadPublishStatus.Ready, first.Status);
        Assert.True(first.PublishSent);
        var edit = Assert.Single(service.Edits);
        Assert.Equal(new[] { "published=True" }, EditMembers(edit.Body));
        Assert.True((await Listed(owner)).Published);
        service.ClearRequests();

        var second = await UploadPublish(owner, selection);

        Assert.Equal(HumanLookUploadPublishStatus.Ready, second.Status);
        Assert.False(second.PublishSent);
        Assert.Empty(service.Edits);
        // Listed() asserts exactly one entry for the bundle.
        Assert.Equal(HumanCatalogueFixture.Label, (await Listed(owner)).Name);
        Assert.Equal(owner.Package.Manifest.BundleId, selection.Chosen(PlayerA)?.Bundle.BundleId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedOrUncertainUploadNeverPublishesOrChooses(bool answerLost)
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        // The first commit request is refused (nothing committed) or its answer is lost (it may have committed).
        var commits = 0;
        service.Intercept = (request, _) =>
            request.Method == HttpMethod.Post && FakeAppearanceService.Relative(request) == "bundles" && Interlocked.Increment(ref commits) == 1
                ? answerLost
                    ? Task.FromException<HttpResponseMessage>(new HttpRequestException("the answer was lost"))
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))
                : null;
        var selection = new HumanLookSelection();

        var outcome = await UploadPublish(owner, selection);

        Assert.Equal(answerLost ? HumanLookUploadPublishStatus.UploadUncertain : HumanLookUploadPublishStatus.NotUploaded, outcome.Status);
        Assert.False(outcome.PublishSent);
        Assert.EndsWith(HumanLookUploadPublish.NothingPublished, outcome.Line, StringComparison.Ordinal);
        Assert.Empty(service.Edits);
        Assert.DoesNotContain(service.RequestsOf(PlayerA.Value), IsPatch);
        Assert.DoesNotContain(service.RequestsOf(PlayerA.Value), IsDelete);
        Assert.Equal(1, commits);
        Assert.False(selection.IsLoadedFor(PlayerA));
        Assert.Null(selection.Chosen(PlayerA));
    }

    // ---- The Upload & Publish stages; Ready is only the outcome ----

    private static Task<HumanLookUploadPublishOutcome> UploadPublishStaged(Owner owner, HumanLookSelection selection, List<HumanLookUploadProgress> stages) =>
        HumanLookUploadPublish.RunAsync(
            token => HumanLookCatalogue.UploadAsync(owner.Package, HumanCatalogueFixture.Label, PlayerA, owner.Store, owner.Cache, owner.Transfer, token,
                stage => { lock (stages) stages.Add(stage); }),
            PlayerA, owner.Transfer, selection, () => true, CancellationToken.None, stage => { lock (stages) stages.Add(stage); });

    private static List<HumanLookUploadStage> Order(List<HumanLookUploadProgress> stages)
    {
        var order = new List<HumanLookUploadStage>();
        foreach (var stage in stages.Select(progress => progress.Stage))
        {
            if (order.Count == 0 || order[^1] != stage)
                order.Add(stage);
        }
        return order;
    }

    [Fact]
    public async Task UploadAndPublishReportsEachStageInOrderAndNoneSaysReady()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        var stages = new List<HumanLookUploadProgress>();

        var outcome = await UploadPublishStaged(owner, new HumanLookSelection(), stages);

        Assert.Equal(HumanLookUploadPublishStatus.Ready, outcome.Status);
        Assert.Equal(
            new[]
            {
                HumanLookUploadStage.CheckingServer, HumanLookUploadStage.UploadingFiles, HumanLookUploadStage.Finishing,
                HumanLookUploadStage.CheckingOwnership, HumanLookUploadStage.Publishing, HumanLookUploadStage.Refreshing,
            },
            Order(stages));
        Assert.All(stages, stage => Assert.DoesNotContain("Ready", stage.Text, StringComparison.Ordinal));
        var uploading = stages.Where(stage => stage.Stage == HumanLookUploadStage.UploadingFiles && stage.File is not null).ToList();
        Assert.NotEmpty(uploading);
        Assert.All(uploading, stage =>
        {
            Assert.Equal(owner.Package.Manifest.Blobs.Count, stage.Total);
            Assert.InRange(stage.FileFraction ?? 0, 0, 1);
        });
        Assert.False(stages.Single(stage => stage.Stage == HumanLookUploadStage.Refreshing).AlreadyPublished);
    }

    [Fact]
    public async Task NothingMissingSkipsTheFileStagesAndAnAlreadyPublishedLookSendsNoPublication()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        Assert.Equal(HumanLookUploadStatus.Uploaded, (await Upload(owner)).Status);
        Assert.True((await HumanLookCatalogue.PublishAsync(owner.Transfer, owner.Package.Manifest.BundleId, CancellationToken.None)).Succeeded);
        var stages = new List<HumanLookUploadProgress>();

        var outcome = await UploadPublishStaged(owner, new HumanLookSelection(), stages);

        Assert.Equal(HumanLookUploadPublishStatus.Ready, outcome.Status);
        Assert.Equal(new[] { HumanLookUploadStage.CheckingServer, HumanLookUploadStage.CheckingOwnership, HumanLookUploadStage.Refreshing }, Order(stages));
        Assert.True(stages[^1].AlreadyPublished);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedOrUncertainUploadNeverReachesAPublicationStage(bool answerLost)
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        var commits = 0;
        service.Intercept = (request, _) =>
            request.Method == HttpMethod.Post && FakeAppearanceService.Relative(request) == "bundles" && Interlocked.Increment(ref commits) == 1
                ? answerLost
                    ? Task.FromException<HttpResponseMessage>(new HttpRequestException("the answer was lost"))
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))
                : null;
        var stages = new List<HumanLookUploadProgress>();

        var outcome = await UploadPublishStaged(owner, new HumanLookSelection(), stages);

        Assert.NotEqual(HumanLookUploadPublishStatus.Ready, outcome.Status);
        Assert.Equal(new[] { HumanLookUploadStage.CheckingServer }, Order(stages));
    }

    [Fact]
    public void TheUploadViewPublishesTheStageAndTheOutcomeAsOneRecord()
    {
        var view = new HumanUploadView();
        Assert.Null(view.Current.Stage);
        var sink = view.Begin();
        Assert.Equal(HumanLookUploadStage.PreparingPackage, view.Current.Stage?.Stage);
        sink(new HumanLookUploadProgress(HumanLookUploadStage.CheckingServer));
        Assert.Equal(HumanLookUploadStage.CheckingServer, view.Current.Stage?.Stage);

        view.End("uploaded as bundle 12345678");
        var ended = view.Current;
        Assert.Null(ended.Stage);
        Assert.Equal("uploaded as bundle 12345678", ended.Last);
        // A report after the end is dropped: no stage beside the new outcome.
        sink(new HumanLookUploadProgress(HumanLookUploadStage.Refreshing));
        Assert.Same(ended, view.Current);

        // A new run keeps the last line until it ends, and an old run's sink never writes into it.
        var next = view.Begin();
        sink(new HumanLookUploadProgress(HumanLookUploadStage.Publishing));
        Assert.Equal(HumanLookUploadStage.PreparingPackage, view.Current.Stage?.Stage);
        Assert.Equal("uploaded as bundle 12345678", view.Current.Last);
        next(new HumanLookUploadProgress(HumanLookUploadStage.Finishing));
        Assert.Equal(HumanLookUploadStage.Finishing, view.Current.Stage?.Stage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARejectedOrUnknownPublicationIsReportedWithNoRetryUndoOrChoice(bool answerLost)
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        Assert.Equal(HumanLookUploadStatus.Uploaded, (await Upload(owner)).Status);
        service.ClearRequests();
        // The only edit of a reused private bundle is its publication: refused, or its answer lost.
        var patches = 0;
        service.Intercept = (request, _) =>
        {
            if (!IsPatchRequest(request))
                return null;
            Interlocked.Increment(ref patches);
            return answerLost
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("the answer was lost"))
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        };
        var selection = new HumanLookSelection();

        var outcome = await UploadPublish(owner, selection);

        Assert.Equal(answerLost ? HumanLookUploadPublishStatus.PublishUnknown : HumanLookUploadPublishStatus.PublishRejected, outcome.Status);
        Assert.True(outcome.PublishSent);
        Assert.Contains(answerLost ? "may or may not be published" : "publishing it was refused", outcome.Line, StringComparison.Ordinal);
        Assert.Contains("nothing is retried or undone", outcome.Line, StringComparison.Ordinal);
        // One publication attempt; no unpublication, deletion or second attempt.
        Assert.Equal(1, patches);
        Assert.Single(service.RequestsOf(PlayerA.Value), IsPatch);
        Assert.DoesNotContain(service.RequestsOf(PlayerA.Value), IsDelete);
        Assert.False(selection.IsLoadedFor(PlayerA));
        Assert.Null(selection.Chosen(PlayerA));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public async Task ACompletionFromAnObsoleteConnectionNeverChoosesALook(int stillCurrent, bool published)
    {
        // The connection is current for the first stillCurrent checks only: after the upload, before the
        // publication, after the reload, and before the choice.
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        var selection = new HumanLookSelection();
        var checks = 0;

        var outcome = await UploadPublish(owner, selection, () => ++checks <= stillCurrent);

        Assert.Equal(HumanLookUploadPublishStatus.Obsolete, outcome.Status);
        Assert.Equal(stillCurrent + 1, checks);
        Assert.Equal(published, outcome.PublishSent);
        Assert.Equal(published, (await Listed(owner)).Published);
        Assert.DoesNotContain("Ready in Actors", outcome.Line, StringComparison.Ordinal);
        // A reload completed only before the last check, and nothing was chosen.
        Assert.Equal(stillCurrent == 3, selection.IsLoadedFor(PlayerA));
        Assert.Null(selection.Chosen(PlayerA));
        Assert.DoesNotContain(service.RequestsOf(PlayerA.Value), IsDelete);
    }

    [Fact]
    public async Task APublishedLookTheRefreshCannotOfferIsReportedAsNotChosen()
    {
        var service = new FakeAppearanceService { AcceptHumanPackages = true };
        using var owner = NewOwner(service);
        Assert.Equal(HumanLookUploadStatus.Uploaded, (await Upload(owner)).Status);
        // After the publication, the reload's manifest read fails, so the row cannot be classified as a human look.
        var publishedNow = false;
        service.Intercept = (request, _) =>
        {
            if (IsPatchRequest(request))
                publishedNow = true;
            return publishedNow && request.Method == HttpMethod.Get &&
                request.RequestUri!.AbsolutePath.EndsWith("/manifest", StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))
                    : null;
        };
        var selection = new HumanLookSelection();

        var outcome = await UploadPublish(owner, selection);

        Assert.Equal(HumanLookUploadPublishStatus.PublishedNotChosen, outcome.Status);
        Assert.True(outcome.PublishSent);
        Assert.True((await Listed(owner)).Published);
        Assert.Contains("not chosen for Actors", outcome.Line, StringComparison.Ordinal);
        Assert.DoesNotContain("Ready in Actors", outcome.Line, StringComparison.Ordinal);
        Assert.Null(selection.Chosen(PlayerA));
    }

    [Theory]
    [InlineData(AppearanceTransferStatus.Forbidden, true)]
    [InlineData(AppearanceTransferStatus.Refused, true)]
    [InlineData(AppearanceTransferStatus.ServerBusy, true)]
    [InlineData(AppearanceTransferStatus.ConnectionInterrupted, false)]
    [InlineData(AppearanceTransferStatus.TimedOut, false)]
    [InlineData(AppearanceTransferStatus.ServerError, false)]
    [InlineData(AppearanceTransferStatus.InvalidResponse, false)]
    [InlineData(AppearanceTransferStatus.Cancelled, false)]
    public void APublicationIsDefinitelyRefusedOnlyOnAnAnswerThatSaysSo(AppearanceTransferStatus status, bool refused)
    {
        Assert.Equal(refused, HumanLookUploadPublish.PublishDefinitelyRefused(status));
    }

    private sealed class GizmoFixture
    {
        internal List<(HumanActorState Basis, Vector3 Position, float Yaw)> Sent { get; } = [];
        internal TaskCompletionSource<ServerCommandResult>? Reply { get; private set; }
        internal HumanActorState? Current { get; set; }
        internal long Session { get; set; } = 1;
        internal HumanGizmoController Gizmo { get; }

        internal GizmoFixture(HumanActorState state)
        {
            Current = state;
            Gizmo = new HumanGizmoController((basis, position, yaw) =>
            {
                Sent.Add((basis, position, yaw));
                Reply = new TaskCompletionSource<ServerCommandResult>();
                return Reply.Task;
            }, id => Current?.ObjectId == id ? Current : null, () => Session);
            Gizmo.Select(state.ObjectId);
        }

        internal void Accept(HumanActorState updated) =>
            Reply!.SetResult(new ServerCommandResult(ServerCommandStatus.Completed,
                new ObjectMutationCompletion(Guid.NewGuid(), ObjectMutationCompletionKind.Update, false, new ServerSequence(2), updated, null)));
    }

    [Fact]
    public void AGizmoMoveSendsOneUpdateKeepingTheYawAndWaitsForTheEvent()
    {
        var state = Human(PlayerA, TestLocations.SharedScene, yaw: 0.5f);
        var fixture = new GizmoFixture(state);

        fixture.Gizmo.BeginDrag(state);
        fixture.Gizmo.Drag(new Vector3(4, 2, 3), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 2f));
        fixture.Gizmo.Drag(new Vector3(5, 2, 3), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 2f));
        Assert.Equal(HumanGizmoPhase.Dragging, fixture.Gizmo.View.Phase);
        Assert.Empty(fixture.Sent);
        fixture.Gizmo.EndDrag();

        var sent = Assert.Single(fixture.Sent);
        Assert.Equal((state, new Vector3(5, 2, 3), 0.5f), sent);
        Assert.Equal(HumanGizmoPhase.Saving, fixture.Gizmo.View.Phase);
        Assert.False(fixture.Gizmo.Apply(state, new Vector3(6, 2, 3), 0.5f));

        var moved = state with { Revision = new ObjectRevision(2), Position = new Vector3State(5, 2, 3) };
        fixture.Accept(moved);
        fixture.Gizmo.Pump();
        // A reply is not authority: still saving until the event shows a newer revision.
        Assert.Equal(HumanGizmoPhase.Saving, fixture.Gizmo.View.Phase);
        fixture.Current = moved;
        fixture.Gizmo.Pump();
        Assert.Equal(HumanGizmoPhase.Idle, fixture.Gizmo.View.Phase);
        Assert.Null(fixture.Gizmo.View.Message);
        Assert.Single(fixture.Sent);
    }

    [Fact]
    public void AGizmoRotateKeepsThePositionAndTakesOnlyTheHeading()
    {
        var state = Human(PlayerA, TestLocations.SharedScene, yaw: 0f);
        var fixture = new GizmoFixture(state);
        fixture.Gizmo.SetMode(FurnitureGizmoMode.Rotate);

        fixture.Gizmo.BeginDrag(state);
        var tilted = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f);
        fixture.Gizmo.Drag(new Vector3(9, 9, 9), tilted);
        fixture.Gizmo.EndDrag();

        var sent = Assert.Single(fixture.Sent);
        Assert.Equal(new Vector3(1, 2, 3), sent.Position);
        Assert.Equal(ActorLocalObjectHost.YawOf(Quaternion.Normalize(tilted)), sent.Yaw, 5);
    }

    [Fact]
    public void AGizmoMoveAndTurnTakesThePositionAndTheHeading()
    {
        // The combined mode for humans; a ring that only jittered keeps the facing.
        var state = Human(PlayerA, TestLocations.SharedScene, yaw: 0f);
        var fixture = new GizmoFixture(state);
        fixture.Gizmo.SetMode(FurnitureGizmoMode.MoveAndTurn);

        fixture.Gizmo.BeginDrag(state);
        var tilted = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f);
        fixture.Gizmo.Drag(new Vector3(2, 2, 3), tilted);
        fixture.Gizmo.EndDrag();

        var sent = Assert.Single(fixture.Sent);
        Assert.Equal(new Vector3(2, 2, 3), sent.Position);
        Assert.Equal(ActorLocalObjectHost.YawOf(Quaternion.Normalize(tilted)), sent.Yaw, 5);

        var still = Human(PlayerA, TestLocations.SharedScene, yaw: 0f);
        var other = new GizmoFixture(still);
        other.Gizmo.SetMode(FurnitureGizmoMode.MoveAndTurn);
        other.Gizmo.BeginDrag(still);
        other.Gizmo.Drag(new Vector3(2, 2, 3), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1e-6f));
        other.Gizmo.EndDrag();
        var moved = Assert.Single(other.Sent);
        Assert.Equal(new Vector3(2, 2, 3), moved.Position);
        Assert.Equal(0f, moved.Yaw);
    }

    [Fact]
    public void AClickARefusalAndAConnectionChangeSendNothingFurther()
    {
        var state = Human(PlayerA, TestLocations.SharedScene, yaw: 0.25f);
        var fixture = new GizmoFixture(state);

        // A click without a move sends nothing.
        fixture.Gizmo.BeginDrag(state);
        fixture.Gizmo.EndDrag();
        Assert.Empty(fixture.Sent);
        Assert.Equal(HumanGizmoPhase.Idle, fixture.Gizmo.View.Phase);

        // A refusal ends the save with its reason; nothing is retried.
        Assert.True(fixture.Gizmo.Apply(state, new Vector3(2, 2, 3), state.Yaw));
        fixture.Reply!.SetResult(new ServerCommandResult(ServerCommandStatus.Rejected, RejectReason: ProtocolRejectReason.StaleRevision));
        fixture.Gizmo.Pump();
        Assert.Equal(HumanGizmoPhase.Idle, fixture.Gizmo.View.Phase);
        Assert.Equal("Someone else changed it first; it was not moved.", fixture.Gizmo.View.Message);
        Assert.Single(fixture.Sent);

        // A connection change during a drag discards it.
        fixture.Gizmo.BeginDrag(state);
        fixture.Gizmo.Drag(new Vector3(3, 2, 3), Quaternion.Identity);
        fixture.Session = 2;
        fixture.Gizmo.Pump();
        Assert.Equal(HumanGizmoPhase.Idle, fixture.Gizmo.View.Phase);
        fixture.Gizmo.EndDrag();
        Assert.Single(fixture.Sent);

        // Selecting another human discards a drag; Apply for an unselected human is refused.
        fixture.Gizmo.BeginDrag(state);
        fixture.Gizmo.Drag(new Vector3(3, 2, 3), Quaternion.Identity);
        fixture.Gizmo.Select(null);
        fixture.Gizmo.EndDrag();
        Assert.False(fixture.Gizmo.Apply(state, new Vector3(3, 2, 3), state.Yaw));
        Assert.Single(fixture.Sent);

        // Not connected: no drag starts.
        fixture.Gizmo.Select(state.ObjectId);
        fixture.Session = 0;
        fixture.Gizmo.BeginDrag(state);
        Assert.Equal(HumanGizmoPhase.Idle, fixture.Gizmo.View.Phase);
        Assert.Equal("Not connected.", fixture.Gizmo.View.Message);
    }

    [Fact]
    public void ApplyWithNothingChangedSendsNothing()
    {
        var state = Human(PlayerA, TestLocations.SharedScene, yaw: 0.25f);
        var fixture = new GizmoFixture(state);
        Assert.False(fixture.Gizmo.Apply(state, new Vector3(1, 2, 3), 0.25f));
        Assert.Equal("Nothing to change.", fixture.Gizmo.View.Message);
        Assert.Empty(fixture.Sent);
    }

    [Fact]
    public void TheDraftAppliesPositionAndFacingOnlyFromTheShownRevision()
    {
        var state = Human(PlayerA, TestLocations.SharedScene, yaw: 0f);
        var draft = new HumanActorDraft();
        draft.Sync(state, locked: false);
        Assert.Equal(FurnitureDraftApplyStatus.NothingChanged, draft.TryApply().Status);

        draft.Edit(new Vector3(1.0001f, 2, 3), 0.005f);
        Assert.Equal(FurnitureDraftApplyStatus.NothingChanged, draft.TryApply().Status);

        draft.Edit(new Vector3(4, 2, 3), 90f);
        var ready = draft.TryApply();
        Assert.Equal(FurnitureDraftApplyStatus.Ready, ready.Status);
        Assert.Equal(state, ready.Basis);
        Assert.Equal(new Vector3(4, 2, 3), ready.Position);
        Assert.Equal(MathF.PI / 2, ready.Yaw, 4);

        draft.Edit(new Vector3(float.NaN, 2, 3), 90f);
        Assert.Equal(FurnitureDraftApplyStatus.Invalid, draft.TryApply().Status);
        draft.Edit(new Vector3(ActorLimits.MaximumCoordinate * 2, 2, 3), 90f);
        Assert.Equal(FurnitureDraftApplyStatus.Invalid, draft.TryApply().Status);

        // Changed meanwhile: nothing is sent, the draft shows the current values.
        draft.Edit(new Vector3(7, 2, 3), 0f);
        draft.Sync(state with { Revision = new ObjectRevision(2), Position = new Vector3State(8, 2, 3) }, locked: true);
        Assert.Equal(FurnitureDraftApplyStatus.Stale, draft.TryApply().Status);
        Assert.Equal(new Vector3(8, 2, 3), draft.Position);
    }
}
