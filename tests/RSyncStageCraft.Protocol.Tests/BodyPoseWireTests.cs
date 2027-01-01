using System.Text;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class BodyPoseWireTests
{
    [Fact]
    public void OnlyAdmittedExactKeysAndOneCompletePatchAreAccepted()
    {
        var frames = Protocol8GoldenFixtures.Valid();
        var codec = new ObjectControlMessageCodec();
        var edit = Encoding.UTF8.GetString(frames["valid/update-human-pose.json"]);
        bool Accept(string json) => codec.TryDecode(Encoding.UTF8.GetBytes(json), out _, out _);
        var catalog = new[] { "idle", "stand1", "stand2", "stand3", "stand4", "stand5", "stand6", "ground", "ground2", "ground3", "ground4", "chair", "chair2", "chair3", "chair4", "chair5", "sleep", "sleep2", "sleep3" };
        Assert.Equal(1, HumanBodyPose.CatalogRevision);
        foreach (var pose in catalog)
            Assert.True(Accept(edit.Replace("chair",pose)));
        foreach (var member in new[] { "null","true","{}","[]","643","\"Chair\"","\"chair \"","\" sleep\"",
            "\"chair6\"","\"stand7\"","\"ground5\"","\"sleep4\"","\"sleep1\"","\"chair1\"","\"ground1\"","\"stand0\"","\"8002\"","\"smile\"","\"\"","\"sleep\",\"face\":0","\"ground\",\"bodyPose\":\"chair\"" })
            Assert.False(Accept(edit.Replace("\"chair\"",member)), member);
        Assert.False(Accept(edit.Replace(",\"bodyPose\":\"chair\"","")));
        Assert.False(Accept(edit.Replace("bodyPose","BodyPose")));
        Assert.False(Accept(edit.Replace("humanPose","humanTransform")));
        Assert.False(Accept(edit.Replace("Version\":11","Version\":10")));
        Assert.False(Accept(edit.Replace("Version\":11","Version\":12")));
        var create = Encoding.UTF8.GetString(frames["valid/create-object-human.json"]);
        Assert.False(Accept(create.Replace("\"weaponVisibility\":","\"bodyPose\":\"chair\",\"weaponVisibility\":")));
        foreach (var frame in frames.Values.Select(b => Encoding.UTF8.GetString(b)).Where(f => f.Contains("\"bodyPose\":\"idle\"")))
        {
            Assert.True(Accept(frame));
            Assert.False(Accept(frame.Replace("\"bodyPose\":\"idle\",","")));
            Assert.False(Accept(frame.Replace("\"bodyPose\":\"idle\"","\"bodyPose\":null")));
            Assert.False(Accept(frame.Replace("\"bodyPose\":\"idle\"","\"bodyPose\":\"chair6\"")));
            foreach (var pose in catalog)
                Assert.True(Accept(frame.Replace("\"bodyPose\":\"idle\"", $"\"bodyPose\":\"{pose}\"")));
        }
    }
}
