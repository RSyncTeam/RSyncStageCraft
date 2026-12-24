using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>One confirmation at a time, tied to the exact place and connected session.</summary>
internal sealed partial class SceneToolsPanel(PluginConnection connection, Func<ClientPlace?> location,
    Func<PlayerPose?> pose, SelectionCoordinator selection, Func<string, bool> protectedPath, Func<uint, string?> layoutZone)
{
    private static readonly Vector4 Warning = new(1f, .76f, .37f, 1f);
    private SceneOperations Operations => connection.Service.Scenes;
    private Task<ServerCommandResult>? command;
    private CancellationTokenSource? cancellation;
    private long serial;
    private SceneLocation here;
    private string message = "";
    private bool furniture = true, lights = true;
    private PreviewClearCompleted? clear;
    private RestoreStatusCompleted? restore;
    private long requested, expires;
    private bool reviewConfirmed, commandStale, reviewDismissed;

    private static void ObserveFailure(Task task) =>
        _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    internal enum Access { Invalid, CatchingUp, Ready }

    internal static Access CheckAccess(long expected, long current, SceneLocation place, SceneLocation? actual,
        ServerConnectionState state) =>
        expected == 0 || expected != current || place != actual ? Access.Invalid : state switch
        {
            ServerConnectionState.SyncReady => Access.Ready,
            ServerConnectionState.Syncing => Access.CatchingUp,
            _ => Access.Invalid,
        };

    private Access Context => CheckAccess(serial, connection.Service.SessionSerial, here, location()?.Scene,
        connection.Service.Status.State);
    private bool SameContext => Context != Access.Invalid;

    private void Invalidate()
    {
        cancellation?.Cancel();
        cancellation?.Dispose();
        cancellation = null;
        if (command != null) commandStale = true;
        message = "";
        reviewConfirmed = false;
        ResetLayouts();
        Dismiss();
    }

    private void Dismiss()
    {
        clear = null;
        restore = null;
        drag = null;
        motion = null;
        moving = false;
        placing = false;
        placement = null;
        export = null;
        geometry = null;
    }

    internal void Draw(SceneLocation place)
    {
        if (here != place || !SameContext)
        {
            Invalidate();
            here = place;
            serial = connection.Service.SessionSerial;
        }
        if (!SameContext) return;
        Observe();
        ObserveFile();
        shown = true;
        if (LayoutsOpen)
        {
            if (ImGui.Button("Close layouts"))
            {
                Dismiss();
                ResetLayouts();
            }
            ImGui.Separator();
            return;
        }
        DrawTools(false);
        ImGui.Separator();
    }

    private void DrawTools(bool layouts)
    {
        if (Context != Access.Ready)
        {
            ImGui.TextDisabled("Catching up with the scene. Your selection is preserved.");
            return;
        }
        using var id = ImRaii.PushId("rsc-scene-tools");
        if (message.Length > 0) ImGui.TextWrapped(message);
        if (layouts && fileTask != null && !saving && !DialogOpen && !Operations.HasUncertainOperation)
        {
            using var disabled = ImRaii.Disabled(true);
            DrawLayouts();
            return;
        }
        if (command != null || fileTask != null || DialogOpen)
        {
            ImGui.TextDisabled("Waiting for the current action…");
            return;
        }
        if (Operations.HasUncertainOperation)
        {
            ImGui.TextColored(Warning, "Previous result unknown");
            ImGui.TextWrapped("Return to the same account and location. Check the scene before continuing.");
            if (Operations.PendingAction(here, serial) is not { } action)
            {
                ImGui.TextWrapped("Reconnect, then open the original location with the same account.");
                return;
            }
            if (Operations.RequiresReview)
            {
                ImGui.Checkbox("I reconnected and checked the new scene", ref reviewConfirmed);
                using var disabled = ImRaii.Disabled(!reviewConfirmed);
                if (ImGui.Button("Refresh recovery without repeating the change"))
                    Start(t => Operations.ResolveFromSessionAsync(here, serial, true, t));
            }
            else if (ImGui.Button($"Retry {action} with the same request"))
                Start(t => Operations.ResolveFromSessionAsync(here, serial, false, t));
            return;
        }

        if (clear is { } preview)
        {
            var remaining = expires - Environment.TickCount64;
            if (remaining <= 0)
            {
                clear = null;
                message = "Preview expired. Preview again before clearing.";
                return;
            }
            Counts(preview.FurnitureCount, preview.LightCount);
            ImGui.TextWrapped($"Only your objects here will be removed. Preview expires in {(remaining + 999) / 1000}s.");
            ImGui.TextWrapped("One recovery per location, available until restored, replaced or the server restarts.");
            if (preview.ReplacesRecovery)
                ImGui.TextColored(Warning, "Warning: the previous recovery here will be replaced.");
            if (ImGui.Button("Confirm clear"))
                Start(t => Operations.ClearFromPreviewAsync(here, preview, true, serial, t));
            CancelButton();
            return;
        }
        if (restore is { } recovery)
        {
            Counts(recovery.FurnitureCount, recovery.LightCount);
            ImGui.TextWrapped($"Estimated free slots: {recovery.AvailableSlots}. Restored objects get new IDs and may overlap existing work.");
            if (recovery.AvailableSlots < recovery.FurnitureCount + recovery.LightCount)
                ImGui.TextColored(Warning, "Space is limited. Confirming can request safe reclamation.");
            if (ImGui.Button("Confirm restore"))
                Start(t => Operations.RestoreFromPreviewAsync(here, recovery, true, serial, t));
            CancelButton();
            return;
        }
        if (placing || export != null)
        {
            DrawPreview();
            return;
        }
        if (layouts)
        {
            DrawLayouts();
            return;
        }
        if (ImGui.Button("Layouts…"))
        {
            clearOptions = false;
            OpenLayouts();
            return;
        }
        ImGui.SameLine();
        if (ImGui.Button("Clear scene…")) clearOptions = !clearOptions;
        ImGui.SameLine();
        if (ImGui.Button("Restore…"))
        {
            clearOptions = false;
            Start(t => Operations.StatusAsync(here, t));
            return;
        }
        if (!clearOptions) return;
        ImGui.TextDisabled("Clear my objects here");
        ImGui.Checkbox("Furnishings", ref furniture);
        ImGui.SameLine();
        ImGui.Checkbox("Point lights", ref lights);
        using (ImRaii.Disabled(!furniture && !lights))
            if (ImGui.Button("Preview clear"))
            {
                Start(t => Operations.PreviewAsync(here, furniture, lights, t));
                return;
            }
    }

    private static void Counts(int items, int points) =>
        ImGui.TextUnformatted($"Furnishings: {items}    Point lights: {points}");

    private void CancelButton()
    {
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) Dismiss();
    }

    private void Start(Func<CancellationToken, Task<ServerCommandResult>> send)
    {
        if (Context != Access.Ready || command != null) return;
        reviewDismissed = false;
        Dismiss();
        reviewConfirmed = false;
        message = "";
        requested = Environment.TickCount64;
        cancellation = new();
        commandStale = false;
        command = send(cancellation.Token);
        ObserveFailure(command);
    }

    // A recovery review also returns RestoreStatusCompleted. Match the reply itself
    // so switching tabs cannot re-arm either kind of confirmation.
    internal static bool ShowReply(bool dismissed, object? reply) =>
        !dismissed || reply is not (PreviewClearCompleted or RestoreStatusCompleted);

    private void Observe()
    {
        if (command is not { IsCompleted: true } task) return;
        command = null;
        cancellation?.Dispose();
        cancellation = null;
        if (commandStale) return;
        if (!task.IsCompletedSuccessfully)
        {
            _ = task.Exception;
            message = "No result received. Check the shared scene.";
            return;
        }
        var result = task.Result;
        if (!result.Completed)
        {
            message = result.Describe();
            if (result.RefreshedStatus is { } refresh)
                message += $" Estimated free slots: {refresh.AvailableSlots}. Check recovery again before confirming.";
            return;
        }
        if (!ShowReply(reviewDismissed, result.SceneReply)) return;
        switch (result.SceneReply)
        {
            case PreviewClearCompleted preview:
                expires = requested + 1000L * preview.ExpiresInSeconds;
                clear = preview;
                break;
            case RestoreStatusCompleted recovery:
                if (recovery.RecoveryId.HasValue) restore = recovery;
                else message = "No recovery is available here.";
                break;
            case SceneOperationCompleted done:
                var action = done.OperationKind switch
                {
                    SceneOperationKind.Clear => "Cleared",
                    SceneOperationKind.Restore => "Restored",
                    _ => "Imported",
                };
                if (done.OperationKind == SceneOperationKind.ImportLayout) ForgetLayout();
                message = $"{action} {done.FurnitureCount} furnishings and {done.LightCount} lights. Local display may take a moment.";
                break;
        }
    }
}
