using Dalamud.Game.Command;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class MainWindowCommandTests
{
    [Fact]
    public void OpenAndSubsequentFocusAreQueuedWithoutAConnection()
    {
        var handlers = new Dictionary<string, CommandInfo>();
        using var command = new MainWindowCommand(handlers.TryAdd, handlers.Remove, null);
        Assert.False(command.TryConsume());
        var info = handlers["/rsc"];
        Assert.True(info.ShowInHelp);
        info.Handler("/rsc", "");
        info.Handler("/rsc", "");
        Assert.True(command.TryConsume());
        Assert.False(command.TryConsume());
        // Arguments are never interpreted as connection or settings commands.
        info.Handler("/rsc", "connect");
        Assert.True(command.TryConsume());
        Assert.False(command.TryConsume());
    }

    [Fact]
    public void CollisionLeavesTheExistingCommandAlone()
    {
        var existing = new CommandInfo((_, _) => { });
        var handlers = new Dictionary<string, CommandInfo> { ["/rsc"] = existing };
        var warnings = new List<string>();
        using (var command = new MainWindowCommand(handlers.TryAdd, handlers.Remove, warnings.Add))
            Assert.False(command.TryConsume());
        Assert.Same(existing, handlers["/rsc"]);
        Assert.Single(warnings);
    }

    [Fact]
    public void FailedRegistrationLeavesTheNormalPluginAvailableAndDoesNotClaimOwnership()
    {
        var warnings = new List<string>();
        var removed = false;
        using (var command = new MainWindowCommand((_, _) => throw new InvalidOperationException(),
                   _ => removed = true, warnings.Add))
            Assert.False(command.TryConsume());
        Assert.False(removed);
        Assert.Single(warnings);
    }

    [Fact]
    public void UnloadDropsQueuedAndLateRequestsAndRemovesOnlyOnce()
    {
        var handlers = new Dictionary<string, CommandInfo>();
        var removed = new List<string>();
        var command = new MainWindowCommand(handlers.TryAdd, name =>
        {
            removed.Add(name);
            return handlers.Remove(name);
        }, null);
        var info = handlers["/rsc"];
        info.Handler("/rsc", "");
        command.Dispose();
        Assert.False(command.TryConsume());
        info.Handler("/rsc", "");
        Assert.False(command.TryConsume());
        command.Dispose();
        Assert.Empty(handlers);
        Assert.Equal("/rsc", Assert.Single(removed));
    }

    [Fact]
    public void FailedRemovalDoesNotInterruptShutdown()
    {
        var warnings = new List<string>();
        var command = new MainWindowCommand((_, _) => true, _ => throw new InvalidOperationException(), warnings.Add);
        command.Dispose();
        Assert.Single(warnings);
    }
}
