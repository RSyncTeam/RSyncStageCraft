using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Test the compression preference publication protocol,
/// including the authority and its receipt,
/// first use and migration, adoption as a compare-and-set, recovery and every
/// interruption point of both publications, exact tokens, owned-name
/// cleanup, pending choices and compatibility with the strict
/// state reader. Real files in a temporary settings folder and the real
/// record lock file; the production entry points throughout.
/// </summary>
public sealed class StoragePreferenceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-c4-preference", Guid.NewGuid().ToString("N"));
    private readonly StorageLayout layout;

    public StoragePreferenceTests()
    {
        layout = new StorageLayout(Path.Combine(root, "config"));
        Directory.CreateDirectory(layout.ConfigDirectory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private FileStorageLocks Locks() => new(layout);

    /// <summary>The saved Dalamud configuration (beside the settings folder, as Dalamud keeps it).</summary>
    private string ConfigurationFile => Path.Combine(root, "RSyncStageCraft.json");

    private string AuthorityPath => StoragePreferences.AuthorityPath(layout);

    private string ReceiptPath => StoragePreferences.ReceiptPath(layout);

    private StoragePreferenceState Load(out bool published, Action<string>? checkpoint = null) =>
        StoragePreferences.Load(layout, Locks(), () => StoragePreferences.ReadConfiguration(ConfigurationFile), out published, checkpoint);

    /// <summary>A load whose migration input records whether it was read at all.</summary>
    private StoragePreferenceState LoadNoting(out bool migrated, out bool published)
    {
        var read = false;
        var state = StoragePreferences.Load(layout, Locks(), () =>
        {
            read = true;
            return StorageMigrationInput.On;
        }, out published);
        migrated = read;
        return state;
    }

    private StorageCompressionPreferenceRecord Authority()
    {
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(AuthorityPath, out StorageCompressionPreferenceRecord? record, StoragePreferences.MaximumBytes));
        return record!;
    }

    private StorageCompressionPreferenceReceipt Receipt()
    {
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(ReceiptPath, out StorageCompressionPreferenceReceipt? receipt, StoragePreferences.MaximumBytes));
        return receipt!;
    }

    private string[] PreferenceFiles() =>
        Directory.GetFiles(layout.ConfigDirectory, "compression-preference*").Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray();

    private static Action<string> CrashAt(string point) => at =>
    {
        if (at == point)
            throw new Crash();
    };

    [Theory]
    [InlineData(null, "On", "Adopted")]
    [InlineData("{\"Version\":1,\"ConnectEnabled\":true}", "On", "Adopted")]
    [InlineData("{\"CompressNewFiles\":null}", "On", "Adopted")]
    [InlineData("{\"CompressNewFiles\":true}", "On", "Migrated")]
    [InlineData("{\"CompressNewFiles\":false}", "Off", "Migrated")]
    public void FirstUseMigratesTheSavedConfigurationOnceOrAdoptsOn(string? configuration, string value, string origin)
    {
        if (configuration is not null)
            File.WriteAllText(ConfigurationFile, configuration);

        var state = Load(out var published);

        Assert.True(published);
        Assert.True(state.Available);
        var authority = Authority();
        Assert.Equal(StorageCompressionPreferenceRecord.CurrentFormat, authority.Format);
        Assert.Equal(value, authority.Value);
        Assert.Equal(origin, authority.Origin);
        Assert.Equal(1, authority.Revision);
        Assert.Equal(new StoragePreferenceToken(authority.AuthorityId, 1, Enum.Parse<StorageCompressionValue>(value)), state.Token);
        var receipt = Receipt();
        Assert.Equal(authority.AuthorityId, receipt.AuthorityId);
        Assert.Equal(StorageCompressionPreferenceReceipt.Published, receipt.State);
        Assert.Equal(StorageCompressionPreferenceReceipt.FirstUse, receipt.Origin);
        Assert.Null(receipt.TemporaryName);
        Assert.Null(receipt.PreservedName);
        Assert.Equal(new[] { StoragePreferences.AuthorityFile, StoragePreferences.ReceiptFile }.Order(StringComparer.Ordinal), PreferenceFiles());

        // The configuration is a migration input once only: a later load never reads it again.
        File.WriteAllText(ConfigurationFile, "{\"CompressNewFiles\":false}");
        var again = LoadNoting(out var migrated, out var publishedAgain);
        Assert.False(migrated);
        Assert.False(publishedAgain);
        Assert.Equal(state.Token, again.Token);
    }

    [Theory]
    [InlineData("{\"CompressNewFiles\":\"yes\"}")]
    [InlineData("{\"CompressNewFiles\":1}")]
    [InlineData("{\"CompressNewFiles\":{}}")]
    [InlineData("{\"CompressNewFiles\":")]
    [InlineData("[]")]
    public void AnUnreadableMigrationInputWritesNoRecordAndIsNeverTakenAsUnset(string configuration)
    {
        File.WriteAllText(ConfigurationFile, configuration);

        var state = Load(out var published);

        Assert.False(published);
        Assert.False(state.Available);
        Assert.Equal(StoragePreferences.ConfigurationReason, state.Reason);
        Assert.Equal(StoragePreferenceRepair.Choose, state.Repair);
        Assert.Empty(PreferenceFiles());
        Assert.EndsWith("Choose On or Off to replace it.", StoragePreferenceCache.Line(state, null, false));
    }

    [Fact]
    public void TheMigrationReadIsBoundedAndTellsAMissingFileFromAnUnreadableOne()
    {
        Assert.Equal(StorageMigrationInput.Unset, StoragePreferences.ReadConfiguration(ConfigurationFile));
        Assert.Equal(StorageMigrationInput.Unreadable, StoragePreferences.ReadConfiguration(null));
        File.WriteAllBytes(ConfigurationFile, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("{\"CompressNewFiles\":true}")).ToArray());
        Assert.Equal(StorageMigrationInput.On, StoragePreferences.ReadConfiguration(ConfigurationFile));
        File.WriteAllBytes(ConfigurationFile, Array.Empty<byte>());
        Assert.Equal(StorageMigrationInput.Unreadable, StoragePreferences.ReadConfiguration(ConfigurationFile));
        File.Delete(ConfigurationFile);
        Directory.CreateDirectory(ConfigurationFile);
        Assert.Equal(StorageMigrationInput.Unreadable, StoragePreferences.ReadConfiguration(ConfigurationFile));
        Directory.Delete(ConfigurationFile);
        using (var large = new FileStream(ConfigurationFile, FileMode.CreateNew))
            large.SetLength(StoragePreferences.MaximumConfigurationBytes + 1);
        Assert.Equal(StorageMigrationInput.Unreadable, StoragePreferences.ReadConfiguration(ConfigurationFile));
    }

    [Fact]
    public void TheLockHeldAtLoadDecidesAndWritesNothingAndTheNextLoadTriesAgain()
    {
        File.WriteAllText(ConfigurationFile, "{\"CompressNewFiles\":true}");
        using (var held = new FileStorageLocks(layout).TryRecord())
        {
            Assert.NotNull(held);
            var state = Load(out var published);
            Assert.False(published);
            Assert.Equal(StoragePreferences.BusyReason, state.Reason);
            Assert.Equal(StoragePreferenceRepair.Wait, state.Repair);
            Assert.Empty(PreferenceFiles());
        }
        Assert.Equal(StorageCompressionValue.On, Load(out var later).Token!.Value.Value);
        Assert.True(later);
    }

    [Fact]
    public void AdoptionIsACompareAndSetFromUnsetAndNeverWritesOverOff()
    {
        // B's explicit Off came first (a first use of its own): A's load adopts nothing.
        var off = StoragePreferences.Choose(layout, Locks(), on: false);
        Assert.Equal(StoragePreferenceCommitKind.Committed, off.Kind);
        var loaded = Load(out var published);
        Assert.False(published);
        Assert.Equal(off.State!.Token, loaded.Token);
        Assert.Equal("Explicit", Authority().Origin);

        // An Unset still on disk under the lock becomes On (revision + 1, the same id).
        var id = Authority().AuthorityId;
        StorageFiles.Write(AuthorityPath, new StorageCompressionPreferenceRecord(StorageCompressionPreferenceRecord.CurrentFormat, "Unset", 4, "Adopted", id));
        var adopted = Load(out var adoptedNow);
        Assert.True(adoptedNow);
        Assert.Equal(new StoragePreferenceToken(id, 5, StorageCompressionValue.On), adopted.Token);
        Assert.Equal(StoragePreferenceOrigin.Adopted, adopted.Origin);
    }

    [Fact]
    public void AnExplicitCommitKeepsTheIdAndRaisesTheRevisionAndOnlyAnExactTokenIsCurrent()
    {
        var first = Load(out _).Token!.Value;
        var next = StoragePreferences.Choose(layout, Locks(), on: false);
        Assert.Equal(StoragePreferenceCommitKind.Committed, next.Kind);
        var second = next.State!.Token!.Value;
        Assert.Equal(first.AuthorityId, second.AuthorityId);
        Assert.Equal(first.Revision + 1, second.Revision);
        Assert.Equal(StoragePreferenceOrigin.Explicit, next.State.Origin);
        Assert.False(StoragePreferences.IsCurrent(layout, first));
        Assert.True(StoragePreferences.IsCurrent(layout, second));
        Assert.False(StoragePreferences.IsCurrent(layout, second with { Value = StorageCompressionValue.On }));
        // An absent or unreadable authority is never Current.
        File.WriteAllText(AuthorityPath, "{");
        Assert.False(StoragePreferences.IsCurrent(layout, second));
        File.Delete(AuthorityPath);
        Assert.False(StoragePreferences.IsCurrent(layout, second));
    }

    [Fact]
    public void AReplacementWithTheSameRevisionNumberSupersedesTheOldTokenAndAPeerCacheNoticesIt()
    {
        var x1 = Load(out _).Token!.Value;
        StoragePreferences.Choose(layout, Locks(), on: true);
        var x3 = StoragePreferences.Choose(layout, Locks(), on: true).State!.Token!.Value;
        var peer = new StoragePreferenceCache(layout, null);
        Assert.Equal(x3, peer.Refresh().Token);

        File.WriteAllText(AuthorityPath, "not a record");
        Assert.False(peer.Refresh().Available);
        var y1 = StoragePreferences.Choose(layout, Locks(), on: false).State!.Token!.Value;

        // A's (X, 1, On) against the recovery's (Y, 1, Off).
        Assert.Equal(1, y1.Revision);
        Assert.NotEqual(x1.AuthorityId, y1.AuthorityId);
        Assert.False(StoragePreferences.IsCurrent(layout, x1));
        Assert.False(StoragePreferences.IsCurrent(layout, x3));
        Assert.Equal(y1, peer.Refresh().Token);
    }

    // Handling an unreadable preference and recovering it

    [Fact]
    public void AnUnreadableAuthorityIsPausedAndLoggedOnceAndAChoiceReplacesItKeepingAByteEqualCopy()
    {
        Load(out _);
        var original = "{\"format\":\"rsc-compression-preference-1\",\"value\":\"Maybe\"}"u8.ToArray();
        File.WriteAllBytes(AuthorityPath, original);
        var problems = new List<string>();
        var cache = new StoragePreferenceCache(layout, problems.Add);
        Assert.Equal(StoragePreferences.UnreadableReason, cache.Refresh().Reason);
        cache.Refresh();
        Assert.Single(problems);
        Assert.Equal("The compression setting could not be read; RSC is not changing compression. Choose On or Off to replace it.",
            StoragePreferenceCache.Line(cache.State, null, false));
        var loaded = LoadNoting(out var migrated, out var published);
        Assert.False(loaded.Available);
        Assert.False(migrated);
        Assert.False(published);

        var at = new DateTime(2026, 12, 7, 4, 12, 14, DateTimeKind.Utc);
        var chosen = StoragePreferences.Choose(layout, Locks(), on: false, utcNow: () => at);

        Assert.Equal(StoragePreferenceCommitKind.Committed, chosen.Kind);
        var token = chosen.State!.Token!.Value;
        Assert.Equal(1, token.Revision);
        Assert.Equal(StorageCompressionValue.Off, token.Value);
        var receipt = Receipt();
        Assert.Equal(token.AuthorityId, receipt.AuthorityId);
        Assert.Equal(StorageCompressionPreferenceReceipt.Published, receipt.State);
        Assert.Equal(StorageCompressionPreferenceReceipt.Recovery, receipt.Origin);
        Assert.True(StoragePreferences.IsPreservedName(receipt.PreservedName));
        Assert.StartsWith(StoragePreferences.PreservedPrefix + "20261207T041214Z-", receipt.PreservedName);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(layout.ConfigDirectory, receipt.PreservedName!)));
        Assert.Equal(token, cache.Refresh().Token);
    }

    [Fact]
    public void ALargeUnreadableAuthorityIsPreservedByStreamingAndOneOverTheCopyBoundIsLeftForTheOwner()
    {
        Load(out _);
        var large = RandomNumberGenerator.GetBytes(300 * 1024);
        File.WriteAllBytes(AuthorityPath, large);
        Assert.Equal(StoragePreferences.UnreadableReason, StoragePreferences.Current(layout).Reason);
        var chosen = StoragePreferences.Choose(layout, Locks(), on: true);
        Assert.Equal(StoragePreferenceCommitKind.Committed, chosen.Kind);
        Assert.Equal(large, File.ReadAllBytes(Path.Combine(layout.ConfigDirectory, Receipt().PreservedName!)));

        using (var stream = new FileStream(AuthorityPath, FileMode.Create))
            stream.SetLength(StoragePreferences.MaximumPreservedBytes + 1);
        var preserved = Directory.GetFiles(layout.ConfigDirectory, StoragePreferences.PreservedPrefix + "*").Length;
        var refused = StoragePreferences.Choose(layout, Locks(), on: false);
        Assert.Equal(StoragePreferenceCommitKind.Refused, refused.Kind);
        Assert.Equal(StoragePreferenceRepair.ByHand, refused.Repair);
        Assert.Equal(StoragePreferences.TooLargeReason, refused.Refusal);
        Assert.Equal(StoragePreferences.MaximumPreservedBytes + 1, new FileInfo(AuthorityPath).Length);
        Assert.Equal(preserved, Directory.GetFiles(layout.ConfigDirectory, StoragePreferences.PreservedPrefix + "*").Length);
    }

    [Fact]
    public void ARepeatedChoiceAfterAFailedPublicationReusesItsCopyAndOtherBytesStayProtected()
    {
        Load(out _);
        var original = "{\"broken\":"u8.ToArray();
        File.WriteAllBytes(AuthorityPath, original);
        string[] Preserved() => Directory.GetFiles(layout.ConfigDirectory, StoragePreferences.PreservedPrefix + "*");

        // The publication fails after the copy was made; the copy stays.
        Assert.Throws<Crash>(() => StoragePreferences.Choose(layout, Locks(), on: false, CrashAt("recovery:receipt:written")));
        var copy = Assert.Single(Preserved());
        Assert.Equal(original, File.ReadAllBytes(copy));

        // Each repeated choice reuses that copy (the same bytes): nothing is copied again, also when it fails once more.
        var points = new List<string>();
        Assert.Throws<Crash>(() => StoragePreferences.Choose(layout, Locks(), on: false, at =>
        {
            points.Add(at);
            if (at == "recovery:authority:written")
                throw new Crash();
        }));
        Assert.Contains("recovery:reused", points);
        Assert.DoesNotContain("recovery:preserved", points);
        Assert.Equal(copy, Assert.Single(Preserved()));
        var chosen = StoragePreferences.Choose(layout, Locks(), on: false);
        Assert.Equal(StoragePreferenceCommitKind.Committed, chosen.Kind);
        Assert.Equal(copy, Assert.Single(Preserved()));
        Assert.Equal(Path.GetFileName(copy), Receipt().PreservedName);
        Assert.Equal(original, File.ReadAllBytes(copy));

        // Changed bytes get a copy of their own; a copy of other bytes (even one in RSC's own grammar) is never reused or changed.
        var foreign = Path.Combine(layout.ConfigDirectory, StoragePreferences.PreservedPrefix + "20200101T000000Z-0123456789a0.json");
        File.WriteAllBytes(foreign, new byte[] { 7, 7, 7 });
        var changed = "{\"other\":"u8.ToArray();
        File.WriteAllBytes(AuthorityPath, changed);
        Assert.Equal(StoragePreferenceCommitKind.Committed, StoragePreferences.Choose(layout, Locks(), on: true).Kind);
        Assert.Equal(3, Preserved().Length);
        Assert.Equal(changed, File.ReadAllBytes(Path.Combine(layout.ConfigDirectory, Receipt().PreservedName!)));
        Assert.Equal(original, File.ReadAllBytes(copy));
        Assert.Equal(new byte[] { 7, 7, 7 }, File.ReadAllBytes(foreign));

        // The series is bounded: with the bound reached and no equal copy, no further copy is made and nothing is replaced.
        for (var index = 1; Preserved().Length < StoragePreferences.MaximumPreservedCopies; index++)
            File.WriteAllBytes(Path.Combine(layout.ConfigDirectory, StoragePreferences.PreservedPrefix + $"20200101T00000{index}Z-0123456789a{index}.json"),
                new[] { (byte)index });
        var third = "{\"third\":"u8.ToArray();
        File.WriteAllBytes(AuthorityPath, third);
        var refused = StoragePreferences.Choose(layout, Locks(), on: false);
        Assert.Equal(StoragePreferenceCommitKind.Refused, refused.Kind);
        Assert.Equal(StoragePreferences.CopiesReason, refused.Refusal);
        Assert.Equal(StoragePreferenceRepair.ByHand, refused.Repair);
        Assert.Equal(StoragePreferences.MaximumPreservedCopies, Preserved().Length);
        Assert.Equal(third, File.ReadAllBytes(AuthorityPath));
        Assert.Equal(original, File.ReadAllBytes(copy));

        // A cache that met this refusal keeps the by-hand instruction, not "Choose On or Off", until the
        // setting is available again.
        var cache = new StoragePreferenceCache(layout, null);
        Assert.Contains("Choose On or Off", StoragePreferenceCache.Line(cache.Refresh(), null, false), StringComparison.Ordinal);
        cache.RefusedByHand(refused.Refusal!);
        var byHand = StoragePreferenceCache.Line(cache.Refresh(), null, false);
        Assert.Contains(StoragePreferences.CopiesReason, byHand, StringComparison.Ordinal);
        Assert.Contains("cannot fix this", byHand, StringComparison.Ordinal);
        Assert.Equal(StoragePreferenceRepair.ByHand, cache.State.Repair);
        File.Delete(AuthorityPath);
        Assert.Equal(StoragePreferenceCommitKind.Committed, StoragePreferences.Choose(layout, Locks(), on: true).Kind);
        Assert.Null(StoragePreferenceCache.Line(cache.Refresh(), null, false));
        Assert.True(cache.State.On);
    }

    [Fact]
    public void APreservedCopyThatCannotBeMadeStopsRecoveryAndLeavesTheOriginalAndTheOtherFile()
    {
        var source = Path.Combine(layout.ConfigDirectory, "source.bin");
        var destination = Path.Combine(layout.ConfigDirectory, "destination.bin");
        File.WriteAllBytes(source, [1, 2, 3]);
        File.WriteAllBytes(destination, [9]);
        Assert.False(StoragePreferences.CopyVerified(source, destination, 1024));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(destination));
        // Over the bound: no copy is left behind.
        var bounded = Path.Combine(layout.ConfigDirectory, "bounded.bin");
        Assert.False(StoragePreferences.CopyVerified(source, bounded, 2));
        Assert.False(File.Exists(bounded));
        Assert.True(StoragePreferences.CopyVerified(source, bounded, 3));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(bounded));
    }

    [Fact]
    public void AnAuthorityOrReceiptThatIsAFolderIsRefusedAndNeverFollowedMovedOrDeleted()
    {
        Directory.CreateDirectory(AuthorityPath);
        var state = StoragePreferences.Current(layout);
        Assert.Equal(StoragePreferenceRepair.ByHand, state.Repair);
        var line = StoragePreferenceCache.Line(state, null, false)!;
        Assert.Contains("cannot fix this", line);
        Assert.DoesNotContain("to replace it", line);
        var refused = StoragePreferences.Choose(layout, Locks(), on: true);
        Assert.Equal(StoragePreferenceCommitKind.Refused, refused.Kind);
        Assert.Equal(StoragePreferenceRepair.ByHand, refused.Repair);
        Assert.True(Directory.Exists(AuthorityPath));
        Assert.Empty(PreferenceFiles());
        Assert.False(Load(out var published).Available);
        Assert.False(published);

        Directory.Delete(AuthorityPath);
        Assert.True(Load(out _).Available);
        File.Delete(ReceiptPath);
        Directory.CreateDirectory(ReceiptPath);
        Assert.Equal(StoragePreferenceRepair.ByHand, StoragePreferences.Current(layout).Repair);
        Assert.Equal(StoragePreferenceCommitKind.Refused, StoragePreferences.Choose(layout, Locks(), on: false).Kind);
        Assert.True(Directory.Exists(ReceiptPath));
    }

    [Theory]
    [InlineData("first-use:receipt:written")]
    [InlineData("first-use:receipt:moved")]
    [InlineData("first-use:authority:written")]
    [InlineData("first-use:authority:moved")]
    [InlineData("published:written")]
    [InlineData("published:moved")]
    public void FirstUseInterruptedAtEachStepEndsWithOneAuthorityAndNeverMigratesOverAPublishedOne(string point)
    {
        File.WriteAllText(ConfigurationFile, "{\"CompressNewFiles\":true}");
        Assert.Throws<Crash>(() => Load(out _, CrashAt(point)));
        var crashedId = File.Exists(AuthorityPath) ? Authority().AuthorityId : null;

        var state = Load(out var published);

        Assert.True(state.Available);
        Assert.Equal(StorageCompressionValue.On, state.Token!.Value.Value);
        // An authority already published is kept (no second migration); one never published is published by the retry.
        Assert.Equal(crashedId is null, published);
        if (crashedId is not null)
            Assert.Equal(crashedId, state.Token!.Value.AuthorityId);
        Assert.Equal(StorageCompressionPreferenceReceipt.Published, Receipt().State);
        Assert.Equal(state.Token!.Value.AuthorityId, Receipt().AuthorityId);
        Assert.DoesNotContain(PreferenceFiles(), name => name.StartsWith(StoragePreferences.TemporaryPrefix, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("recovery:preserved", false)]
    [InlineData("recovery:receipt:written", false)]
    [InlineData("recovery:receipt:moved", false)]
    [InlineData("recovery:authority:written", false)]
    [InlineData("recovery:authority:moved", true)]
    [InlineData("published:written", true)]
    [InlineData("published:moved", true)]
    public void RecoveryInterruptedAtEachStepNeverMigratesAndKeepsTheOriginalOrItsByteEqualCopy(string point, bool replaced)
    {
        Load(out _);
        var original = "{\"broken\":"u8.ToArray();
        File.WriteAllBytes(AuthorityPath, original);
        Assert.Throws<Crash>(() => StoragePreferences.Choose(layout, Locks(), on: false, CrashAt(point)));

        var state = LoadNoting(out var migrated, out var published);

        Assert.False(migrated);
        Assert.False(published);
        Assert.Equal(replaced, state.Available);
        if (replaced)
        {
            Assert.Equal(StorageCompressionValue.Off, state.Token!.Value.Value);
            Assert.Equal(1, state.Token!.Value.Revision);
            Assert.Equal(StorageCompressionPreferenceReceipt.Published, Receipt().State);
        }
        else
        {
            Assert.Equal(StoragePreferences.UnreadableReason, state.Reason);
            Assert.Equal(original, File.ReadAllBytes(AuthorityPath));
        }
        var preserved = Directory.GetFiles(layout.ConfigDirectory, StoragePreferences.PreservedPrefix + "*");
        Assert.Single(preserved);
        Assert.Equal(original, File.ReadAllBytes(preserved[0]));
        // Only the temporary file named by the receipt was removed. No matching temporary files remain.
        Assert.DoesNotContain(PreferenceFiles(), name => name.StartsWith(StoragePreferences.TemporaryPrefix, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("compression-preference.json.new-x")]
    [InlineData("compression-preference.json.new-0123456789ab")]
    [InlineData("compression-preference.unreadable-20261207T041214Z-0123456789ab.json")]
    public void AFileNoReceiptNamesIsNeverRemovedAndKeepsThePreferenceUnavailable(string name)
    {
        var path = Path.Combine(layout.ConfigDirectory, name);
        File.WriteAllText(path, "not RSC's to remove");

        var state = LoadNoting(out var migrated, out var published);

        Assert.False(state.Available);
        Assert.Equal(StoragePreferences.LeftoverReason, state.Reason);
        Assert.False(migrated);
        Assert.False(published);
        Assert.Equal("not RSC's to remove", File.ReadAllText(path));
        Assert.False(File.Exists(AuthorityPath));
    }

    [Fact]
    public void APublishingFirstUseReceiptRetriesFirstUseAndRemovesOnlyItsOwnTemporaryFile()
    {
        const string own = "compression-preference.json.new-00112233aabb";
        File.WriteAllText(Path.Combine(layout.ConfigDirectory, own), "partial");
        File.WriteAllText(Path.Combine(layout.ConfigDirectory, "unrelated.json"), "kept");
        StorageFiles.Write(ReceiptPath, new StorageCompressionPreferenceReceipt(StorageCompressionPreferenceReceipt.CurrentFormat, new string('d', 32),
            StorageCompressionPreferenceReceipt.Publishing, StorageCompressionPreferenceReceipt.FirstUse, own, null));

        var state = Load(out var published);

        Assert.True(published);
        Assert.True(state.Available);
        Assert.False(File.Exists(Path.Combine(layout.ConfigDirectory, own)));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(layout.ConfigDirectory, "unrelated.json")));
    }

    [Fact]
    public void AnotherLeftoverBesideAPublishingFirstUseReceiptStillMeansUnavailable()
    {
        const string own = "compression-preference.json.new-00112233aabb";
        const string other = "compression-preference.json.new-445566778899";
        File.WriteAllText(Path.Combine(layout.ConfigDirectory, own), "partial");
        File.WriteAllText(Path.Combine(layout.ConfigDirectory, other), "another publication's");
        StorageFiles.Write(ReceiptPath, new StorageCompressionPreferenceReceipt(StorageCompressionPreferenceReceipt.CurrentFormat, new string('d', 32),
            StorageCompressionPreferenceReceipt.Publishing, StorageCompressionPreferenceReceipt.FirstUse, own, null));

        var state = LoadNoting(out var migrated, out _);

        Assert.False(state.Available);
        Assert.False(migrated);
        Assert.False(File.Exists(Path.Combine(layout.ConfigDirectory, own)));
        Assert.True(File.Exists(Path.Combine(layout.ConfigDirectory, other)));
    }

    [Fact]
    public void AReceiptNamingAFolderOrAPathOutsideItsGrammarRemovesNothing()
    {
        const string own = "compression-preference.json.new-00112233aabb";
        Directory.CreateDirectory(Path.Combine(layout.ConfigDirectory, own));
        StorageFiles.Write(ReceiptPath, new StorageCompressionPreferenceReceipt(StorageCompressionPreferenceReceipt.CurrentFormat, new string('d', 32),
            StorageCompressionPreferenceReceipt.Publishing, StorageCompressionPreferenceReceipt.FirstUse, own, null));
        Assert.False(LoadNoting(out var migrated, out _).Available);
        Assert.False(migrated);
        Assert.True(Directory.Exists(Path.Combine(layout.ConfigDirectory, own)));

        // A receipt whose temporary name leaves the settings folder is unreadable: never followed, and never a first use.
        Directory.Delete(Path.Combine(layout.ConfigDirectory, own));
        var outside = Path.Combine(root, "outside.json");
        File.WriteAllText(outside, "kept");
        File.WriteAllText(ReceiptPath, "{\"format\":\"rsc-compression-preference-receipt-1\",\"authorityId\":\"" + new string('d', 32) +
            "\",\"state\":\"Publishing\",\"origin\":\"FirstUse\",\"temporaryName\":\"../outside.json\",\"preservedName\":null}");
        var state = LoadNoting(out migrated, out _);
        Assert.False(state.Available);
        Assert.Equal(StoragePreferences.MissingReason, state.Reason);
        Assert.False(migrated);
        Assert.Equal("kept", File.ReadAllText(outside));
    }

    [Theory]
    [InlineData("compression-preference.json.new-0123456789ab", true, false)]
    [InlineData("compression-preference.unreadable-20261207T041214Z-0123456789ab.json", false, true)]
    [InlineData("compression-preference.json.new-0123456789AB", false, false)]
    [InlineData("compression-preference.json.new-0123456789abc", false, false)]
    [InlineData("../compression-preference.json.new-0123456789ab", false, false)]
    [InlineData("x/compression-preference.json.new-0123456789ab", false, false)]
    [InlineData("x\\compression-preference.json.new-0123456789ab", false, false)]
    [InlineData("C:\\compression-preference.json.new-0123456789ab", false, false)]
    [InlineData("compression-preference.json", false, false)]
    [InlineData("compression-preference-receipt.json", false, false)]
    [InlineData("RSyncStageCraft.json", false, false)]
    [InlineData("compression-preference.unreadable-20261207T041214Z-0123456789ab.json/..", false, false)]
    [InlineData("", false, false)]
    public void TemporaryAndPreservedNamesAreSingleLeavesInTheirOwnGrammar(string name, bool temporary, bool preserved)
    {
        Assert.Equal(temporary, StoragePreferences.IsTemporaryName(name));
        Assert.Equal(preserved, StoragePreferences.IsPreservedName(name));
    }

    [Fact]
    public void AReadableAuthorityWithAMissingUnreadableOrForeignReceiptIsUnavailableAndAChoiceRecovers()
    {
        var first = Load(out _).Token!.Value;
        foreach (var receipt in new Action[]
        {
            () => File.Delete(ReceiptPath),
            () => File.WriteAllText(ReceiptPath, "{"),
            () => StorageFiles.Write(ReceiptPath, Receipt() with { AuthorityId = new string('e', 32) }),
            // Receipt missing both name keys. A serialized null must be explicit.
            () =>
            {
                var current = Receipt();
                File.WriteAllText(ReceiptPath, "{\"format\":\"" + current.Format + "\",\"authorityId\":\"" + current.AuthorityId +
                    "\",\"state\":\"Published\",\"origin\":\"" + current.Origin + "\"}");
            },
        })
        {
            Assert.True(Load(out _).Available);
            receipt();
            var state = LoadNoting(out var migrated, out var published);
            Assert.False(state.Available);
            Assert.Equal(StoragePreferences.MismatchReason, state.Reason);
            Assert.False(migrated);
            Assert.False(published);
            Assert.False(StoragePreferences.IsCurrent(layout, first));
            // An explicit choice recovers: the readable bytes are kept too, and a new id is published with its receipt.
            var chosen = StoragePreferences.Choose(layout, Locks(), on: true);
            Assert.Equal(StoragePreferenceCommitKind.Committed, chosen.Kind);
            first = chosen.State!.Token!.Value;
            Assert.Equal(StorageCompressionPreferenceReceipt.Recovery, Receipt().Origin);
        }
    }

    [Fact]
    public void AMissingAuthorityWithKnownHistoryIsNeverAFirstUse()
    {
        Load(out _);
        File.Delete(AuthorityPath);
        var state = LoadNoting(out var migrated, out var published);
        Assert.False(state.Available);
        Assert.Equal(StoragePreferences.MissingReason, state.Reason);
        Assert.False(migrated);
        Assert.False(published);

        File.WriteAllText(ReceiptPath, "garbage");
        Assert.Equal(StoragePreferences.MissingReason, LoadNoting(out migrated, out _).Reason);
        Assert.False(migrated);

        // An explicit choice creates a new authority (nothing to preserve), never a migration.
        var chosen = StoragePreferences.Choose(layout, Locks(), on: false);
        Assert.Equal(StoragePreferenceCommitKind.Committed, chosen.Kind);
        Assert.Equal(StorageCompressionPreferenceReceipt.Recovery, Receipt().Origin);
        Assert.Null(Receipt().PreservedName);
        Assert.Equal(StorageCompressionValue.Off, StoragePreferences.Current(layout).Token!.Value.Value);
    }

    [Fact]
    public void AListingFailureIsUnavailableAndNeverAFirstUse()
    {
        var unlisted = new StorageLayout(Path.Combine(root, "not-there"));
        var state = StoragePreferences.Current(unlisted);
        Assert.False(state.Available);
        Assert.Equal(StoragePreferences.ListingReason, state.Reason);
    }

    [Fact]
    public void QueuedChoicesKeepOnlyTheNewestWhileTheLockIsHeldAndAnUnloadLogsOnceAndWritesNothing()
    {
        foreach (var (first, newest) in new[] { (false, true), (true, false) })
        {
            foreach (var file in PreferenceFiles())
                File.Delete(Path.Combine(layout.ConfigDirectory, file));
            var cache = new StoragePreferenceCache(layout, null);
            var older = cache.Choose(first);
            var id = cache.Choose(newest);
            Assert.Equal(newest, cache.Pending);
            // The pending choice is named by its request id; the older id marks nothing.
            cache.Wait(older);
            Assert.False(cache.Waiting);
            using (var held = new FileStorageLocks(layout).TryRecord())
            {
                Assert.NotNull(held);
                Assert.Equal(StoragePreferenceCommitKind.Busy, StoragePreferences.Choose(layout, Locks(), cache.Pending!.Value).Kind);
                cache.Wait(id);
                Assert.True(cache.Waiting);
                Assert.Equal(StoragePreferenceCache.NotSavedYet, StoragePreferenceCache.Line(cache.State, cache.Pending, cache.Waiting));
                Assert.Empty(PreferenceFiles());
            }
            var committed = StoragePreferences.Choose(layout, Locks(), cache.Pending!.Value);
            cache.Set(committed.State!);
            cache.Settled(older);
            Assert.Equal(newest, cache.Pending);
            cache.Settled(id);
            Assert.Null(cache.Pending);
            Assert.Null(StoragePreferenceCache.Line(cache.State, cache.Pending, cache.Waiting));
            // The older choice was never written: the authority's first and only revision is the newest.
            Assert.Equal(1, Authority().Revision);
            Assert.Equal(newest ? "On" : "Off", Authority().Value);
        }

        var unloading = new StoragePreferenceCache(layout, null);
        var before = File.ReadAllBytes(AuthorityPath);
        unloading.Choose(true);
        Assert.Equal(StoragePreferenceCache.UnloadProblem, unloading.AtUnload());
        Assert.Null(unloading.AtUnload());
        Assert.Equal(before, File.ReadAllBytes(AuthorityPath));
    }

    // ---------- The correction: compatibility with afc05d1 ----------

    [Fact]
    public void TheStateRecordKeepsAfc05d1sSchemaAndAnOldStrictReaderStillReadsEveryValue()
    {
        var catalogue = new string('b', 32);
        var commit = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, 1, null, catalogue);
        var token = StoragePreferences.Choose(layout, Locks(), on: true).State!.Token!.Value;
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), commit, on: true, () => StoragePreferences.IsCurrent(layout, token)));

        // The bytes afc05d1's serializer writes for this state (golden).
        const string Golden = "{\"format\":\"rsc-storage-compression-state-1\",\"existingFilesConfirmed\":true,\"locations\":[{\"catalogueId\":" +
            "\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\",\"root\":null,\"wanted\":\"Compress\",\"checkRequested\":false,\"lastResult\":null," +
            "\"lastCheck\":null,\"entries\":[],\"stop\":null}]}";
        Assert.Equal(Golden, File.ReadAllText(layout.CompressionStatePath));
        AssertOldReaderRoundTrips(File.ReadAllBytes(layout.CompressionStatePath));

        // Every existing member set: an old strict reader reads it, and writes the same bytes back.
        var hash = new string('c', 64);
        Assert.Null(StorageCompressionStates.Change(layout, Locks(), record => record.With(new StorageLocationState(catalogue,
            Path.Combine(root, "data"), StorageWorkMode.Decompress, true, new StorageWorkResult(1, 2, 3, 4, 5, 6, 7, "result"),
            new StorageWorkResult(0, 0, 0, 0, 0, 0, 8, "check"), [new StorageFileEntry(hash, StorageFileOperation.Compress, true, true, 2, Store: true)],
            new StorageStopMarker(StorageStopKind.Hash, 3, hash, ["look"], true, "STOP", 9))) with { ExistingFilesConfirmed = false }, out _));
        AssertOldReaderRoundTrips(File.ReadAllBytes(layout.CompressionStatePath));

        // Legacy readers ignore the new files. Build afc05d1 enumerates only install-id.previous-* and reads known names.
        var known = typeof(StorageLayout).GetFields().Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { StoragePreferences.AuthorityFile, StoragePreferences.ReceiptFile, StoragePreferences.TemporaryPrefix + "0123456789ab",
            StoragePreferences.PreservedPrefix + "20261207T041214Z-0123456789ab.json" })
        {
            Assert.False(name.StartsWith(StorageLayout.InstallIdPreviousPrefix, StringComparison.OrdinalIgnoreCase), name);
            Assert.DoesNotContain(name, known);
        }
    }

    private static void AssertOldReaderRoundTrips(byte[] bytes)
    {
        var old = JsonSerializer.Deserialize<OldStateRecord>(bytes, OldOptions);
        Assert.NotNull(old);
        Assert.Equal("rsc-storage-compression-state-1", old!.Format);
        Assert.Equal(bytes, JsonSerializer.SerializeToUtf8Bytes(old, OldOptions));
    }

    /// <summary>afc05d1's read options for the legacy records (<c>StorageRecords.cs:111-115</c>), frozen here.</summary>
    private static readonly JsonSerializerOptions OldOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    };

    // afc05d1's state record schema (StorageCompressionState.cs), frozen as separate types: a member added to the production
    // record would make these reads fail, as it would for an older build.

    [JsonConverter(typeof(JsonStringEnumConverter<OldOperation>))]
    internal enum OldOperation
    {
        None,
        Compress,
        Decompress,
    }

    [JsonConverter(typeof(JsonStringEnumConverter<OldStopKind>))]
    internal enum OldStopKind
    {
        Hash,
        Interrupt,
        Listing,
    }

    [JsonConverter(typeof(JsonStringEnumConverter<OldMode>))]
    internal enum OldMode
    {
        None,
        Compress,
        Decompress,
    }

    internal sealed record OldEntry(string Hash, OldOperation Operation, bool Open, bool NeedsHash, int Interrupted, bool Store = false);

    internal sealed record OldStop(OldStopKind Kind, long Generation, string? Hash, IReadOnlyList<string> SavedLooks, bool InCache, string Text, long AtUtcTicks);

    internal sealed record OldResult(int Files, int Changed, int AlreadyInState, int Busy, long LogicalBytes, long OnDiskBytes, long AtUtcTicks, string Text);

    internal sealed record OldLocation(string CatalogueId, string? Root, OldMode Wanted, bool CheckRequested, OldResult? LastResult, OldResult? LastCheck,
        IReadOnlyList<OldEntry> Entries, OldStop? Stop);

    internal sealed record OldStateRecord(string Format, bool ExistingFilesConfirmed, IReadOnlyList<OldLocation> Locations);

    private sealed class Crash : Exception
    {
    }
}
