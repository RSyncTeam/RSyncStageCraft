using Dalamud.Game.Command;

namespace RSyncStageCraft.Ui;

/// <summary>Dispatch only sets a flag. The UI thread consumes it before drawing the windows.</summary>
internal sealed class MainWindowCommand : IDisposable
{
    private const string Name = "/rsc";
    private readonly Action<string>? log;
    private readonly Func<string, bool>? remove;
    private int pending;
    private int disposed;

    internal MainWindowCommand(Func<string, CommandInfo, bool> add, Func<string, bool> remove, Action<string>? log)
    {
        this.log = log;
        var info = new CommandInfo(OnCommand)
        {
            HelpMessage = "Open or focus the RSyncStageCraft window.",
            ShowInHelp = true,
        };
        try
        {
            if (add(Name, info))
            {
                this.remove = remove;
                return;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The shortcut is optional. Keep the normal Open button available.
            log?.Invoke($"Could not register /rsc ({ex.GetType().Name}). Use Dalamud's Open button instead.");
            return;
        }
        log?.Invoke("Could not register /rsc. Use Dalamud's Open button instead.");
    }

    private void OnCommand(string command, string arguments) => Interlocked.Exchange(ref pending, 1);

    internal bool TryConsume() =>
        Interlocked.Exchange(ref pending, 0) != 0 && remove is not null && Volatile.Read(ref disposed) == 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0 || remove is null)
            return;

        try
        {
            if (!remove(Name))
                log?.Invoke("Could not unregister /rsc.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failed removal must not interrupt the rest of plugin shutdown.
            log?.Invoke($"Could not unregister /rsc ({ex.GetType().Name}).");
        }
    }
}
