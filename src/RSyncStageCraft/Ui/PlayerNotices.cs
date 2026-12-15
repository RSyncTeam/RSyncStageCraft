using Dalamud.Interface.ImGuiNotification;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

internal enum PlayerEvent
{
    Ready, Offline, SignIn, Dependencies, Scene, Unconfirmed, Appearance, Upload, Hidden, Storage,
}

/// <summary>Worker threads can only queue event kinds. Text is selected on the UI thread from fixed copy.</summary>
internal sealed class PlayerNotices
{
    private static readonly PlayerEvent[] Events = Enum.GetValues<PlayerEvent>();
    private readonly long?[] last = new long?[Events.Length];
    private int pending;
    private ServerConnectionState? previous;
    private int problems;
    private int uploads;
    private bool announcedReady;
    private bool objectFailure;
    private bool storageIssue;
    private string? objectNotice;
    private string? humanNotice;
    private bool notificationFailure;

    internal void Post(PlayerEvent kind) => Interlocked.Or(ref pending, 1 << (int)kind);

    internal void Observe(ServerConnectionState current, int problemVersion, int ended, bool storagePaused)
    {
        if (previous != current)
        {
            if (current == ServerConnectionState.SyncReady && !announcedReady)
            {
                Post(PlayerEvent.Ready);
                announcedReady = true;
            }
            else if (current == ServerConnectionState.SignInRefused)
                Post(PlayerEvent.SignIn);
            else if (current == ServerConnectionState.Unreachable)
                Post(PlayerEvent.Offline);
            else if (current == ServerConnectionState.WaitingForDependencies)
                Post(PlayerEvent.Dependencies);
            previous = current;
            if (current is not (ServerConnectionState.SyncReady or ServerConnectionState.Syncing))
            {
                objectFailure = false;
                announcedReady = false;
            }
        }
        if (problemVersion != problems)
            Post(PlayerEvent.Appearance);
        else if (ended != uploads)
            Post(PlayerEvent.Upload);
        problems = problemVersion;
        uploads = ended;
        if (storagePaused && !storageIssue)
            Post(PlayerEvent.Storage);
        storageIssue = storagePaused;
    }

    internal void ObserveObjects(IReadOnlyList<FurnitureUnsupportedReport> reports, HumanHostStatusSnapshot? host)
    {
        var failed = false;
        for (var i = 0; i < reports.Count && !failed; i++)
            failed = reports[i].Kind != LocalObjectReportKind.Retrying;
        if (host is not null)
            for (var i = 0; i < host.Objects.Count && !failed; i++)
                failed = host.Objects[i].Refused || host.Objects[i].Kind == HumanHostStatusKind.Stopped;
        if (failed && !objectFailure)
            Post(PlayerEvent.Hidden);
        objectFailure = failed;
    }

    private void ObserveEdit(ref string? previousNote, string? note)
    {
        if (note != previousNote && note is not null && note != "Nothing to change.")
            Post(note.Contains("before the server answered", StringComparison.Ordinal)
                ? PlayerEvent.Unconfirmed : PlayerEvent.Scene);
        previousNote = note;
    }

    internal void Draw(PluginConnection connection, bool showingAppearances)
    {
        Observe(connection.Service.Status.State, connection.HumanAppearanceDebug?.Debug.ProblemVersion ?? 0,
            connection.HumanShared?.UploadsEnded ?? 0, connection.Storage.RequiresAttention);
        ObserveEdit(ref objectNotice, connection.Gizmo.View.Message);
        ObserveEdit(ref humanNotice, connection.HumanGizmo?.View.Message);
        if (Volatile.Read(ref pending) == 0)
            return;
        var batch = Take(Environment.TickCount64);
        foreach (var kind in Events)
        {
            if (showingAppearances && kind == PlayerEvent.Upload)
                continue;
            if ((batch & (1 << (int)kind)) == 0)
                continue;
            try
            {
                Plugin.Notifications.AddNotification(new Notification
                {
                    Title = "RSyncStageCraft",
                    Content = Text(kind),
                    Type = kind switch
                    {
                        PlayerEvent.Ready or PlayerEvent.Upload => NotificationType.Info,
                        PlayerEvent.SignIn or PlayerEvent.Storage => NotificationType.Error,
                        _ => NotificationType.Warning,
                    },
                    InitialDuration = TimeSpan.FromSeconds(6),
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!notificationFailure)
                    Plugin.LogSink.Routine($"Notification unavailable ({ex.GetType().Name}).");
                notificationFailure = true;
            }
        }
    }

    // At most one notification of each kind per burst. Persistent problems remain inline.
    internal int Take(long now)
    {
        var batch = Interlocked.Exchange(ref pending, 0);
        foreach (var kind in Events)
        {
            var index = (int)kind;
            var bit = 1 << index;
            if ((batch & bit) == 0)
                continue;
            if (last[index] is { } shown && now - shown < 6000)
                batch &= ~bit;
            else
                last[index] = now;
        }
        return batch;
    }

    internal static string Text(PlayerEvent kind) => kind switch
    {
        PlayerEvent.Ready => "Connected. Your scene is up to date.",
        PlayerEvent.Offline => "Server unreachable. Check your connection in Settings.",
        PlayerEvent.SignIn => "Sign-in refused. Check your access key in Settings.",
        PlayerEvent.Dependencies => "Waiting for required plugins. Check their status in Settings.",
        PlayerEvent.Scene => "Scene change blocked. Check the selected object or its tab for details.",
        PlayerEvent.Unconfirmed => "No confirmation. Check Scene here after reconnecting before trying again.",
        PlayerEvent.Appearance => "Check Appearances for the latest issue. Verify the result before trying again.",
        PlayerEvent.Upload => "Upload finished. Check the result in Appearances.",
        PlayerEvent.Hidden => "Some objects could not be drawn. Check Scene here and Actors.",
        PlayerEvent.Storage => "Storage needs attention. Check Settings before continuing.",
        _ => "Check RSC for details.",
    };
}

internal sealed record SceneCommandIssue(RscObjectId? Target, string Text, PlayerEvent Event)
{
    internal static SceneCommandIssue? For(ServerCommandResult? result, RscObjectId? target)
    {
        if (result is { Completed: true })
            return null;
        if (result is null || result.OutcomeUnknown)
            return new(target, PlayerNotices.Text(PlayerEvent.Unconfirmed), PlayerEvent.Unconfirmed);
        if (result.Status == ServerCommandStatus.Cancelled)
            return null;
        var text = result.Status == ServerCommandStatus.NotConnected ? UiText.NotConnected : result.Describe();
        return new(target, text, PlayerEvent.Scene);
    }
}
