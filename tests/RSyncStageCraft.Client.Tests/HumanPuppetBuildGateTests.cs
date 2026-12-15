namespace RSyncStageCraft.Tests;

/// <summary>
/// The human product path is in both builds, and the T3-1
/// puppet host and its sequence are in neither. These tests run in both CI
/// jobs, so both builds are checked.
/// </summary>
public sealed class HumanPuppetBuildGateTests
{
    private const string HumanNamespace = "RSyncStageCraft.Core.Actors.Humans";

    private static readonly Type[] ClientTypes = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly.GetTypes();

    private static string[] HumanTypeNames() =>
        ClientTypes.Where(type => type.Namespace == HumanNamespace).Select(type => type.FullName!).ToArray();

    [Fact]
    public void EveryBuildHasTheHumanProductPathAndNoPuppetHost()
    {
        var names = HumanTypeNames();
        foreach (var product in new[] { "HumanActorBaseline", "HumanActorSpawnPlan", "HumanLookCatalogue", "HumanCatalogueStore", "HumanPuppetName" })
            Assert.Contains(HumanNamespace + "." + product, names);
        foreach (var developer in new[] { "HumanPuppetHost", "HumanPuppetT3Sequence", "IHumanT3Probe", "IHumanPuppetBackend", "HumanPuppetW2",
                     "HumanCatalogueSpawnCommand" })
            Assert.DoesNotContain(HumanNamespace + "." + developer, names);
    }
}
