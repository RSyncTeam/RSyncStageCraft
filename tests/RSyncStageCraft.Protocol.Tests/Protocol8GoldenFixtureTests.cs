using System.Text;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

/// <summary>
/// This Protocol against its checked-in protocol-9 golden fixtures
/// (<see cref="Protocol8GoldenFixtures"/>). Any missing, extra or changed
/// file, any byte difference, any decode that does not re-encode exactly, and
/// any malformed fixture that is accepted fails.
/// </summary>
public sealed class Protocol8GoldenFixtureTests
{
    [Fact]
    public void TheCorpusCoversEveryMessageTypeTheHumanKindsAndSceneFormatFour()
    {
        var frames = Protocol8GoldenFixtures.Frames();
        Assert.Equal(Enum.GetValues<ObjectProtocolMessageType>().Order(), frames.Select(frame => frame.Type).Concat(SceneProtocol9Tests.Frames().Concat(LookWireTests.Frames()).Select(f => f.Envelope.MessageType)).Distinct().Order());
        Assert.Contains(frames, frame => frame.Payload is CreateObjectRequest { Payload: HumanActorCreatePayload });
        Assert.Contains(frames, frame => frame.Payload is UpdateObjectRequest { Patch: HumanTransformPatch });
        Assert.Contains(frames, frame => frame.Payload is UpdateObjectRequest { Patch: HumanDisplayPatch });
        Assert.Contains(frames, frame => frame.Payload is ObjectCreatedMessage { State: HumanActorState });
        Assert.Contains(frames, frame => frame.Payload is ObjectDeletedMessage { Tombstone.Kind: RscObjectKind.Human });
        Assert.Contains(frames, frame => frame.Payload is ObjectSnapshotMessage snapshot && snapshot.Objects.Any(state => state is HumanActorState));
        Assert.Contains(frames, frame => frame.Payload is SceneReadCompletion { Document: { FormatVersion: 4 } document } &&
            document.Objects.Any(record => record.Kind == RscObjectKind.Human));
        var visibilities = frames.SelectMany(frame => frame.Payload switch
        {
            ObjectCreatedMessage { State: HumanActorState human } => new[] { human.WeaponVisibility },
            ObjectUpdatedMessage { State: HumanActorState human } => new[] { human.WeaponVisibility },
            UpdateObjectRequest { Patch: HumanDisplayPatch display } => new[] { display.WeaponVisibility },
            SceneReadCompletion { Document: { } document } => document.Objects
                .Where(record => record.Human is not null)
                .Select(record => record.Human!.WeaponVisibility)
                .ToArray(),
            _ => Array.Empty<HumanWeaponVisibility>(),
        }).Distinct().Order();
        Assert.Equal(Enum.GetValues<HumanWeaponVisibility>().Order(), visibilities);
        Assert.Equal(10, ProtocolConstants.CurrentVersion);
        Assert.Equal(4, Core.Scenes.SceneFormat.CurrentVersion);
        Assert.Equal(3, AppearanceLimits.HumanPackageFormatVersion);
    }

    [Fact]
    public void TheCorpusIsDeterministicAndEveryValidFrameRoundTripsAndEveryMalformedOneIsRefused()
    {
        Assert.Equal(Protocol8GoldenFixtures.Hashes(Protocol8GoldenFixtures.Valid().Concat(Protocol8GoldenFixtures.Malformed())),
            Protocol8GoldenFixtures.Hashes(Protocol8GoldenFixtures.Valid().Concat(Protocol8GoldenFixtures.Malformed())));
        Assert.Equal(Protocol8GoldenFixtures.ValidCount, Protocol8GoldenFixtures.Valid().Count);
        Assert.Equal(Protocol8GoldenFixtures.MalformedCount, Protocol8GoldenFixtures.Malformed().Count);
        foreach (var (path, bytes) in Protocol8GoldenFixtures.Valid())
            Assert.True(Reads(path, bytes, out var problem), $"{path}: {problem}");
        foreach (var (path, bytes) in Protocol8GoldenFixtures.Malformed())
            Assert.False(Reads(path, bytes, out _), $"{path} was accepted");
    }

    [Fact]
    public void TheCheckedInFixturesAreExactlyTheCorpus()
    {
        var folder = Protocol8GoldenFixtures.Folder();
        var corpus = new SortedDictionary<string, byte[]>(Protocol8GoldenFixtures.Valid(), StringComparer.Ordinal);
        foreach (var (path, bytes) in Protocol8GoldenFixtures.Malformed())
            corpus.Add(path, bytes);
        var hashes = Protocol8GoldenFixtures.Hashes(corpus);

        if (Environment.GetEnvironmentVariable(Protocol8GoldenFixtures.EmitVariable) is { Length: > 0 } target)
        {
            // The emission step only (never in CI): writes the corpus and its hashes, then the checks below run on what was written.
            foreach (var (path, bytes) in corpus)
            {
                var file = Path.Combine(target, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, bytes);
            }
            File.WriteAllText(Path.Combine(target, Protocol8GoldenFixtures.HashFile), hashes, new UTF8Encoding(false));
            folder = target;
        }

        Assert.True(Directory.Exists(folder), "The protocol-9 golden fixtures are not checked in; run the emission step.");
        Assert.Equal(hashes, File.ReadAllText(Path.Combine(folder, Protocol8GoldenFixtures.HashFile), Encoding.UTF8));
        var onDisk = Directory.EnumerateFiles(folder, "*.json", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(corpus.Keys.ToArray(), onDisk);
        foreach (var (path, bytes) in corpus)
            Assert.True(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(folder, path))), $"{path} differs from the corpus");
    }

    /// <summary>A fixture is read when it decodes, validates and re-encodes to exactly its own bytes.</summary>
    internal static bool Reads(string path, byte[] bytes, out string? problem)
    {
        problem = null;
        if (path.Contains("manifest-", StringComparison.Ordinal))
        {
            var manifest = AppearanceBundleManifest.TryParse(bytes, AppearanceManifestReadOptions.AllowHumanPackages, out var error);
            if (manifest is null)
            {
                problem = error;
                return false;
            }
            if (manifest.FormatVersion != AppearanceLimits.HumanPackageFormatVersion || !manifest.CanonicalBytes.AsSpan().SequenceEqual(bytes))
            {
                problem = "not the canonical format-3 bytes";
                return false;
            }
            return true;
        }
        var codec = new ObjectControlMessageCodec();
        if (!codec.TryDecode(bytes, out var message, out var decodeError) || message is null)
        {
            problem = decodeError.ToString();
            return false;
        }
        if (!codec.TryEncode(message.Envelope, message.Payload, out var again, out var encodeError))
        {
            problem = encodeError.ToString();
            return false;
        }
        if (!again.AsSpan().SequenceEqual(bytes))
        {
            problem = "re-encoded to other bytes";
            return false;
        }
        return true;
    }
}
