using System.Text;
using RSyncStageCraft.Core.Authentication;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class CatalogHandshakeTests
{
    [Theory]
    [InlineData("", true)]
    [InlineData(",\"poseCatalogRevision\":0", true)]
    [InlineData(",\"poseCatalogRevision\":2", true)]
    [InlineData(",\"poseCatalogRevision\":-1", true)]
    [InlineData(",\"poseCatalogRevision\":null", false)]
    [InlineData(",\"poseCatalogRevision\":\"1\"", false)]
    [InlineData(",\"poseCatalogRevision\":1.0", false)]
    [InlineData(",\"poseCatalogRevision\":1,\"poseCatalogRevision\":1", false)]
    [InlineData(",\"poseCatalogRevision\":1,\"timeline\":8002", false)]
    public void RequireBothSidesBeforeActivation(string replacement, bool mismatch)
    {
        const string field = ",\"poseCatalogRevision\":1";
        byte[] Alter(byte[] input)
        {
            var raw = Encoding.UTF8.GetString(input);
            Assert.Contains(field, raw);
            return Encoding.UTF8.GetBytes(raw.Replace(field, replacement));
        }

        var key = $"rsc1.{new string('a',32)}.{new string('b',64)}";
        var buffer = new char[key.Length];
        var request = AuthenticationMessageCodec.EncodeRequest(key, new(11), new(true,true,true));
        Assert.True(AuthenticationMessageCodec.TryReadRequest(request, buffer, out _, out _));
        Assert.False(AuthenticationMessageCodec.TryReadRequest(Alter(request), buffer, out var hello, out var ready, out var refused));
        Assert.Equal(mismatch, refused);
        Assert.Equal(default, hello);
        Assert.Equal(default, ready);

        var authorization = AuthenticationMessageCodec.EncodeAuthorization(new(1, 2, 3, "synthetic"));
        Assert.True(AuthenticationMessageCodec.TryReadAuthorization(authorization, out _));
        Assert.False(AuthenticationMessageCodec.TryReadAuthorization(Alter(authorization), out var result, out var denied));
        Assert.Equal(mismatch, denied);
        Assert.Equal(default, result);
    }
}
