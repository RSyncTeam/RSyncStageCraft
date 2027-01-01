using System.Text;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class LookWireTests
{
    internal static IEnumerable<ObjectControlMessage> Frames()
    {
        var codec = new ObjectControlMessageCodec();
        using var input = File.OpenRead(Path.Combine(Protocol8GoldenFixtures.Folder(),"..","Looks11.jsonl"));
        using var reader = new StreamReader(input);
        while (reader.ReadLine() is { } line)
        {
            Assert.True(codec.TryDecode(Encoding.UTF8.GetBytes(line),out var frame,out var reason),reason.ToString());
            Assert.True(codec.TryEncode(frame!.Envelope,frame.Payload,out var bytes,out _));
            Assert.Equal(line,Encoding.UTF8.GetString(bytes));
            foreach (var invalid in new[] { line.Replace("000000000500","000000000000").Replace("prepare\"","Prepare\""),
                line.Replace("commit\"","COMMIT\""),line.Replace("\"serial\":1","\"serial\":0"),
                line.Replace("\"serial\":0,",""),line.Replace("\"protocolVersion\":11","\"protocolVersion\":9") })
                if (invalid!=line) Assert.False(codec.TryDecode(Encoding.UTF8.GetBytes(invalid),out _,out _));
            yield return frame;
        }
    }

    [Fact]
    public void AllLookActionsAndOutcomesAreCanonical()
    {
        var frames=Frames().ToArray();
        Assert.Equal(Enum.GetValues<LookAction>().Order(),frames.Select(x=>x.Payload).OfType<LookRequest>().Select(x=>x.Action).Order());
        Assert.Equal(Enum.GetValues<LookResult>().Order(),frames.Select(x=>x.Payload).OfType<LookReply>().Select(x=>x.Result).Order());
    }
}
