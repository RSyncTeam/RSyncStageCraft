using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The skeleton diagnostic's text names what each side loaded, by the
/// game paths its file serves in Penumbra's map, keeps unmatched and unread
/// facts explicit and never carries a file-system path. Synthetic names only.
/// </summary>
public sealed class HumanSkeletonDiagnosticTests
{
    private const string Hair = "chara/human/c1701/skeleton/hair/h0001/skl_c1701h0001.sklb";
    private const string OtherHair = "chara/human/c0101/skeleton/hair/h0001/skl_c0101h0001.sklb";
    private const string ModFile = @"D:\SyntheticMods\Ears\skl_ears.sklb";
    private const string CacheFile = @"X:\rsc-hv6\cache\0123abcd.blob";

    [Fact]
    public void AVanillaPartialIsNamedByTheGamePathItServes() =>
        Assert.Equal("skeleton hair c1701 0001, vanilla", HumanSkeletonDiagnostic.Loaded(Hair, [new AppearanceResourceEntry(Hair, [Hair])]));

    [Fact]
    public void ARedirectedPartialIsNamedByItsGamePathAndNeverByItsFile()
    {
        var map = new[] { new AppearanceResourceEntry(ModFile, [Hair]) };
        Assert.Equal("skeleton hair c1701 0001, redirected", HumanSkeletonDiagnostic.Loaded(ModFile, map));
        // Penumbra's leading tag and the separator do not matter.
        Assert.Equal("skeleton hair c1701 0001, redirected", HumanSkeletonDiagnostic.Loaded("|tag_1|" + ModFile.Replace('\\', '/'), map));
        // A swap: the actual string is another game path.
        Assert.Equal("skeleton hair c1701 0001, swapped", HumanSkeletonDiagnostic.Loaded(OtherHair, [new AppearanceResourceEntry(OtherHair, [Hair])]));
    }

    [Fact]
    public void OneFileServingSeveralGamePathsNamesEachSorted() =>
        Assert.Equal("skeleton hair c0101 0001, redirected / skeleton hair c1701 0001, redirected",
            HumanSkeletonDiagnostic.Loaded(CacheFile, [new AppearanceResourceEntry(CacheFile, [Hair, OtherHair])]));

    [Theory]
    [InlineData(null, true, "no resource")]
    [InlineData(CacheFile, true, "redirected, not matched")]
    [InlineData(CacheFile, false, "redirected, map not read")]
    [InlineData(Hair, true, "skeleton hair c1701 0001, by name only, not matched")]
    [InlineData(Hair, false, "skeleton hair c1701 0001, by name only, map not read")]
    [InlineData("|tag|", true, "unnamed resource")]
    public void WhatCannotBeEstablishedStaysExplicit(string? file, bool withMap, string expected) =>
        Assert.Equal(expected, HumanSkeletonDiagnostic.Loaded(file, withMap ? new[] { new AppearanceResourceEntry(ModFile, [OtherHair]) } : null));

    [Fact]
    public void TheLineComparesEachPartialAndSaysItNamesNoCause()
    {
        string[] stored = ["skeleton partials: 3", "skeleton 0: bones 10, names a, parents b, reference pose c", "skeleton 1: no resource",
            "skeleton 2: bones 5, names d, parents e, reference pose f"];
        string[] player = ["skeleton partials: 3", stored[1], "skeleton 1: no resource", "skeleton 2: bones 6, names x, parents y, reference pose z"];
        var line = HumanSkeletonDiagnostic.Describe(95, stored,
            [Hair, null, CacheFile], [new AppearanceResourceEntry(Hair, [Hair]), new AppearanceResourceEntry(CacheFile, [Hair])], "read",
            [Hair, null, ModFile], [new AppearanceResourceEntry(Hair, [Hair])], "read", player);

        Assert.Equal("skeleton diagnostic (SK-1; updates since the apply 95; it names what each side loaded, not why they differ): " +
            "partials: actor 3, player now 3, entry 3; " +
            "partial 0: actor skeleton hair c1701 0001, vanilla; player now skeleton hair c1701 0001, vanilla, equal to the entry's yes; " +
            "partial 1: actor no resource; player now no resource, equal to the entry's yes; " +
            "partial 2: actor skeleton hair c1701 0001, redirected; player now redirected, not matched, equal to the entry's no; " +
            "actor map read; player map read.", line);
        Assert.DoesNotContain(@":\", line, StringComparison.Ordinal);
        Assert.DoesNotContain("SyntheticMods", line, StringComparison.Ordinal);
        Assert.DoesNotContain("rsc-hv6", line, StringComparison.Ordinal);
    }

    [Fact]
    public void UnreadSidesAndUnequalCountsAreStated()
    {
        string[] stored = ["skeleton partials: 2", "skeleton 0: bones 10", "skeleton 1: bones 4"];
        var line = HumanSkeletonDiagnostic.Describe(0, stored, [Hair], null, "not used: ownership not held after the Penumbra call (gone)",
            null, null, "not read", null);
        Assert.Contains("partials: actor 1, player now not read, entry 2; ", line, StringComparison.Ordinal);
        Assert.Contains("partial 0: actor skeleton hair c1701 0001, by name only, map not read; player now not read, equal to the entry's not read; ", line, StringComparison.Ordinal);
        Assert.Contains("partial 1: actor no partial; player now not read, equal to the entry's not read; ", line, StringComparison.Ordinal);
        Assert.EndsWith("actor map not used: ownership not held after the Penumbra call (gone); player map not read.", line, StringComparison.Ordinal);
    }

    private const nint Actor = 0x2000;
    private const nint Player = 0x1000;
    private const nint Other = 0x3000;
    private static readonly string[] Stored = ["skeleton partials: 1", "skeleton 0: bones 10, names a, parents b, reference pose c"];

    [Fact]
    public void TheReadsRunInOrderAndThePlayersSkeletonIsReadOnlyAfterItIsConfirmedAgain()
    {
        var reads = new FakeReads();
        var line = HumanSkeletonDiagnostic.Collect(Target(), Stored, reads);

        Assert.Equal(new[]
        {
            "files 0x2000", "player", "identity 0x1000", "maps 200 0", "player", "identity 0x1000", "files 0x1000", "summary 0x1000",
        }, reads.Calls);
        Assert.Contains("partial 0: actor skeleton hair c1701 0001, vanilla; player now skeleton hair c1701 0001, vanilla, equal to the entry's yes; ",
            line, StringComparison.Ordinal);
        Assert.EndsWith("actor map read; player map read.", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("replaced at another address")]
    [InlineData("replaced at the same address")]
    [InlineData("unreadable")]
    public void APlayerThatChangesDuringThePenumbraCallIsNeverReadThroughItsOldAddress(string change)
    {
        var reads = new FakeReads();
        reads.DuringMaps = () =>
        {
            switch (change)
            {
                case "removed":
                    reads.Table = 0;
                    break;
                case "replaced at another address":
                    reads.Table = Other;
                    break;
                case "replaced at the same address":
                    reads.PlayerIdentity = new HumanSkeletonDiagnosticIdentity(0, 0x99, 0x99);
                    break;
                default:
                    reads.IdentityThrows = true;
                    break;
            }
        };

        var line = HumanSkeletonDiagnostic.Collect(Target(), Stored, reads);

        var call = reads.Calls.IndexOf("maps 200 0");
        Assert.True(call > 0);
        // After the call: only table and identity reads; no skeleton read of any player address.
        Assert.DoesNotContain(reads.Calls.Skip(call + 1), entry => entry.StartsWith("files ", StringComparison.Ordinal) ||
            entry.StartsWith("summary ", StringComparison.Ordinal));
        Assert.Contains("player now not read, equal to the entry's not read", line, StringComparison.Ordinal);
        Assert.EndsWith("player map unavailable: the player changed or could not be confirmed after the Penumbra call; its skeleton was not read.",
            line, StringComparison.Ordinal);
        // The actor's own facts are kept.
        Assert.Contains("actor map read; ", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AnActorLostDuringThePenumbraCallKeepsItsMapUnusedAndIsNotReadAgain()
    {
        var lost = false;
        var reads = new FakeReads();
        reads.DuringMaps = () => lost = true;
        var line = HumanSkeletonDiagnostic.Collect(Target(() => lost ? "gone" : null), Stored, reads);

        Assert.Single(reads.Calls, entry => entry == "files 0x2000");
        Assert.Contains("actor map not used: ownership not held after the Penumbra call (gone); ", line, StringComparison.Ordinal);
        Assert.Contains("partial 0: actor skeleton hair c1701 0001, by name only, map not read; ", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailingReadIsNotReadAndNeverAnException()
    {
        var reads = new FakeReads { MapsThrow = true };
        var line = HumanSkeletonDiagnostic.Collect(Target(), Stored, reads);
        Assert.EndsWith("actor map not read: the call failed; player map not read: the call failed.", line, StringComparison.Ordinal);
    }

    private static HumanSkeletonDiagnosticTarget Target(Func<string?>? lost = null) => new(Actor, 200, 95, lost ?? (() => null));

    /// <summary>Synthetic reads: a one-partial actor and player; every read is recorded.</summary>
    private sealed class FakeReads : IHumanSkeletonDiagnosticReads
    {
        public List<string> Calls { get; } = [];
        public nint Table { get; set; } = Player;
        public HumanSkeletonDiagnosticIdentity PlayerIdentity { get; set; } = new(0, 0x10, 0x10);
        public bool IdentityThrows { get; set; }
        public bool MapsThrow { get; set; }
        public Action? DuringMaps { get; set; }

        public nint LocalPlayer
        {
            get
            {
                Calls.Add("player");
                return Table;
            }
        }

        public HumanSkeletonDiagnosticIdentity? Identity(nint address)
        {
            Calls.Add(FormattableString.Invariant($"identity 0x{address:x}"));
            if (IdentityThrows)
                throw new InvalidOperationException("synthetic");
            return address == Player ? PlayerIdentity : new HumanSkeletonDiagnosticIdentity(7, 0x77, 0x77);
        }

        public IReadOnlyList<string?>? SkeletonFiles(nint address)
        {
            Calls.Add(FormattableString.Invariant($"files 0x{address:x}"));
            return [Hair];
        }

        public IReadOnlyList<string>? SkeletonSummary(nint address)
        {
            Calls.Add(FormattableString.Invariant($"summary 0x{address:x}"));
            return Stored;
        }

        public (IReadOnlyList<AppearanceResourceEntry>? First, IReadOnlyList<AppearanceResourceEntry>? Second)? ResourcePaths(int first, int second)
        {
            Calls.Add(FormattableString.Invariant($"maps {first} {second}"));
            DuringMaps?.Invoke();
            if (MapsThrow)
                throw new InvalidOperationException("synthetic");
            IReadOnlyList<AppearanceResourceEntry> map = [new AppearanceResourceEntry(Hair, [Hair])];
            return (map, map);
        }
    }
}
