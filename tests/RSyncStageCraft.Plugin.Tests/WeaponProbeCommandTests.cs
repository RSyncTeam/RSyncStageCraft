#nullable enable
#if RSC_DEVELOPMENT

namespace RSyncStageCraft.Tests;

/// <summary>The weapon visibility probe's console steps and its line after the readback, Debug only.</summary>
public sealed class WeaponProbeCommandTests
{
    [Theory]
    // The probe's types are internal, so the theories take their names as text (a public test method cannot take an internal type).
    [InlineData("spawn L1 saved", "L1", "Saved")]
    [InlineData("spawn L1 hidden", "L1", "Hidden")]
    [InlineData("spawn L1 shown", "L1", "Shown")]
    [InlineData("  spawn   My saved look   hidden  ", "My saved look", "Hidden")]
    [InlineData("spawn hidden shown", "hidden", "Shown")]
    public void SpawnTakesTheLastWordAsTheModeAndTheRestAsTheLabel(string text, string label, string mode)
    {
        Assert.Equal(WeaponProbeStep.Spawn, WeaponProbeCommand.TryParse(text, out var parsedLabel, out var parsedMode));
        Assert.Equal(label, parsedLabel);
        Assert.Equal(Enum.Parse<WeaponProbeMode>(mode), parsedMode);
    }

    [Theory]
    [InlineData("status", "Status")]
    [InlineData(" status ", "Status")]
    [InlineData("remove", "Remove")]
    [InlineData(null, "None")]
    [InlineData("", "None")]
    [InlineData("spawn", "None")]
    [InlineData("spawn hidden", "None")]
    [InlineData("spawn L1", "None")]
    [InlineData("spawn L1 Hidden", "None")]
    [InlineData("spawn L1 hide", "None")]
    [InlineData("Spawn L1 hidden", "None")]
    [InlineData("spawnL1 hidden", "None")]
    [InlineData("status now", "None")]
    [InlineData("list", "None")]
    [InlineData("spawn-test-scale L1", "None")]
    public void AnythingElseIsNotAStep(string? text, string expected)
    {
        Assert.Equal(Enum.Parse<WeaponProbeStep>(expected), WeaponProbeCommand.TryParse(text, out var label, out _));
        Assert.Equal(string.Empty, label);
    }

    [Fact]
    public void TheCommandIsTheProbesOwn()
    {
        Assert.Equal("/rscwv", WeaponProbeCommand.Command);
        Assert.Equal("/rscwv spawn <saved look> saved|hidden|shown, /rscwv status, /rscwv remove", WeaponProbeCommand.Usage);
        Assert.Equal("RSC WV ", WeaponProbeRun.LogPrefix);
        Assert.Equal("wv-probe", WeaponProbeRun.HoldFolder);
        Assert.NotEqual(HumanSharedActorRun.HoldFolder, WeaponProbeRun.HoldFolder);
    }

    [Theory]
    [InlineData("Hidden", "Glamourer reports Show false for Equipment.Weapon")]
    [InlineData("Shown", "Glamourer reports Show true for Equipment.Weapon")]
    public void TheEditedDrawsLineSaysItIsNotAVisualCheckAndNamesTheEditedReference(string mode, string start)
    {
        var line = WeaponProbeRun.WeaponLine(Enum.Parse<WeaponProbeMode>(mode), null, referenceChanged: true);

        Assert.StartsWith(start, line, StringComparison.Ordinal);
        Assert.Contains("this is not a visual check", line, StringComparison.Ordinal);
        Assert.Contains("was the edited copy, with only Equipment.Weapon changed", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEditThatChangedNothingInTheReferenceIsNotReportedAsAChange()
    {
        // Case C (a shown look drawn Shown): the reference already held the new value.
        var line = WeaponProbeRun.WeaponLine(WeaponProbeMode.Shown, null, referenceChanged: false);

        Assert.StartsWith("Glamourer reports Show true for Equipment.Weapon", line, StringComparison.Ordinal);
        Assert.Contains("this is not a visual check", line, StringComparison.Ordinal);
        Assert.Contains("already held this value, so the edit changed nothing in it", line, StringComparison.Ordinal);
        Assert.DoesNotContain("with only Equipment.Weapon changed", line, StringComparison.Ordinal);
    }

    [Fact]
    public void TheUnchangedDrawsLineReportsTheStoredSettingOnlyWhenItWasCompared()
    {
        Assert.StartsWith("Glamourer reports Show true for Equipment.Weapon, as saved",
            WeaponProbeRun.WeaponLine(WeaponProbeMode.Saved, (true, true), false), StringComparison.Ordinal);
        Assert.StartsWith("Glamourer reports Show false for Equipment.Weapon, as saved",
            WeaponProbeRun.WeaponLine(WeaponProbeMode.Saved, (false, true), false), StringComparison.Ordinal);
        Assert.StartsWith("the saved look does not apply Equipment.Weapon",
            WeaponProbeRun.WeaponLine(WeaponProbeMode.Saved, (true, false), false), StringComparison.Ordinal);
        Assert.StartsWith("the saved look's Equipment.Weapon has no Show value",
            WeaponProbeRun.WeaponLine(WeaponProbeMode.Saved, (null, true), false), StringComparison.Ordinal);
        Assert.StartsWith("the stored reference's Equipment.Weapon could not be read",
            WeaponProbeRun.WeaponLine(WeaponProbeMode.Saved, null, false), StringComparison.Ordinal);
        foreach (var stored in new (bool? Show, bool Apply)?[] { (true, true), (false, true), (true, false), (null, true), null })
        {
            var line = WeaponProbeRun.WeaponLine(WeaponProbeMode.Saved, stored, false);
            Assert.Contains("this is not a visual check", line, StringComparison.Ordinal);
            Assert.DoesNotContain("edited copy", line, StringComparison.Ordinal);
        }
    }
}
#endif
