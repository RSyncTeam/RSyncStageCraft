using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class AppearanceWindowMessageTests
{
    [Fact]
    public void ALaterSuccessfulLoadClearsAMessageItSupersededAndKeepsOtherResults()
    {
        // A refused transfer's or failed load's message is cleared by the next successful load.
        var message = new AppearanceWindowMessage();
        message.Set("Transfers are disabled on this server.", superseded: true);
        Assert.Equal("Transfers are disabled on this server.", message.Text);
        message.LoadSucceeded();
        Assert.Null(message.Text);

        // The result of any other operation, and a current error, stay until replaced.
        message.Set("Renamed.");
        message.LoadSucceeded();
        Assert.Equal("Renamed.", message.Text);
        message.Set("The appearance operation failed.");
        message.LoadSucceeded();
        Assert.Equal("The appearance operation failed.", message.Text);

        // A cleared or replaced message is not cleared twice, and a new superseded one replaces the old.
        message.Set("Load failed.", superseded: true);
        message.Set("Last upload: done.");
        message.LoadSucceeded();
        Assert.Equal("Last upload: done.", message.Text);
        message.Set(null, superseded: true);
        message.LoadSucceeded();
        Assert.Null(message.Text);
    }
}
