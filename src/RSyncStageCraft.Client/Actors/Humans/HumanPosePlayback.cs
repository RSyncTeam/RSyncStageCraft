using System.Numerics;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Actors.Humans;

public interface IHumanAllocationProof { bool IsUndrawn(nint address); }

/// <summary>Read the RSC-authored default transform on the verified actor, independently of its live position.</summary>
public interface IHumanPoseOrigin { HumanActorPlacement? ReadOrigin(nint actor); }

public enum PoseStep { Lock, Override, Play, Unlock }
public readonly record struct BodyFrame(nint Draw, bool Normal, bool Locked, byte Parameter, ushort Override, bool Observed, ushort Primary = 0, byte Mode = 0);

/// <summary>Game-thread primitives. The baseline revalidates the actor before each operation.</summary>
public interface IHumanPosePort
{
    ushort Resolve(string key);
    BodyFrame Read(nint owned, ushort expected);
    void Apply(nint owned, PoseStep step, ushort clip);
}

public sealed partial class HumanActorBaseline
{
    // One validation per individual write, using the production appearance pipeline.
    private string? PoseIdentity(Actor expected)
    {
        if (!backend.IsAvailable || backend.LocalPlayer == 0) return "game context unavailable";
        if (actor != expected || expected.Plan == null || Stop != null ||
            expected.Phase != HumanActorPhase.Visible || expected.DrawObject == 0) return "actor no longer visible";
        if (Safe(sceneExit) != null) return "scene changed";
        if (OwnershipMismatch(expected) is { } lost) return lost;
        var facts = backend.ReadFacts(expected.Address);
        if (!facts.HasHumanModel) return "human model unavailable";
        if (facts.Targetable) return "actor became targetable";
        if (facts.RawKind != PlayerKind) return "actor kind changed";
        if (!facts.NameTerminated || facts.Name != expected.Name) return "actor identity changed";
        if (DrawObjectOf(expected) != expected.DrawObject) return "draw object changed";
        return OwnershipMismatch(expected);
    }

    // A placement receipt belongs to the shared scene. A playback anchor belongs only
    // to this draw of this local human. Never send it, move to it, or update it on drift.
    private readonly record struct LocalPoseAnchor(HumanActorPlacement Actor, HumanActorPlacement? Model);
    // The split case has weaker evidence: only the internal height differs. Keep
    // its original bound. It cannot justify a displacement of the rendered model.
    private const float MaxSplitHeight = 0.10f;

    private static bool VerticalOnly(HumanActorPlacement at, HumanActorPlacement target) =>
        at.Position.X == target.Position.X && at.Position.Z == target.Position.Z &&
        ActorLimits.IsValidPosition(new(at.Position.X, at.Position.Y, at.Position.Z)) &&
        MathF.Abs(at.Position.Y - target.Position.Y) > PlacementTolerance &&
        YawDifference(at.Rotation, target.Rotation) <= PlacementTolerance &&
        MathF.Abs(at.Rotation - target.Rotation) <= MathF.Tau + PlacementTolerance;

    private static bool SplitHeight(HumanActorPlacement at, HumanActorPlacement target) =>
        VerticalOnly(at, target) && MathF.Abs(at.Position.Y - target.Position.Y) <= MaxSplitHeight;

    private void SampleReveal(Actor live, HumanActorPlacement placement, Func<bool> current)
    {
        live.LocalPose = null;
        live.LocalHeightNote = null;
        live.RevealHeight = null;
        // Preserve the earlier, distinct split-height case. If only the internal
        // position differs, require evidence from reveal as well as settled idle.
        if (live.Reconfirmations != 0 || backend is not IHumanPoseOrigin origin || live.Plan?.Placement is null ||
            live.ShownUpdate != live.Updates || live.VerifiedPlacement != placement ||
            !current() || PoseIdentity(live) != null) return;
        if (backend.ReadPlacement(live.Address) is { } at && IsFinite(at) && SplitHeight(at, placement) &&
            origin.ReadOrigin(live.Address) == placement &&
            ReadsBackAt(backend.ReadDrawnPlacement(live.Address), placement, true) &&
            current() && OwnershipMismatch(live) == null)
            live.RevealHeight = at;
    }

    private string? PoseRefusal(Actor expected, HumanActorPlacement placement, out bool observe)
    {
        observe = false;
        if (PoseIdentity(expected) is { } identity) return identity;
        if (expected.VerifiedPlacement != placement) return "placement revision changed";
        if (backend.ReadPlacement(expected.Address) is not { } at || !IsFinite(at) || !IsFinite(placement))
            return "placement unavailable";

        // A corrected actor must still be at the shared placement, including
        // the rendered model. Never adopt a second displacement as a new sample.
        if (expected.RestoredPlacement)
            return AtRestoredPlacement(expected, placement) ? null : "restored placement changed";

        var local = expected.LocalPose;
        bool offset = Vector3.Distance(at.Position, placement.Position) > PlacementTolerance;
        if (offset || local?.Model != null || (local == null && expected.RevealHeight != null))
        {
            var drawn = backend.ReadDrawnPlacement(expected.Address);
            var origin = (backend as IHumanPoseOrigin)?.ReadOrigin(expected.Address);
            bool onTarget = ReadsBackAt(drawn, placement, true);
            bool together = ReadsBackAt(drawn, at, true);
            bool saved = origin == placement;
            bool permitted = expected.Plan?.Placement != null && saved && VerticalOnly(at, placement);
            if (local is { } anchor)
            {
                // Recheck BOTH original observations. Never adopt a later offset, even
                // if the model and actor move in lockstep or return to the target.
                if (!permitted || !ReadsBackAt(at, anchor.Actor, true) ||
                    anchor.Model is not { } model || drawn is not { } visible ||
                    !ReadsBackAt(visible, model, true))
                    return PositionFailure(at, placement, onTarget, together, saved, anchor.Actor);

                if (ReadsBackAt(model, placement, true))
                {
                    if (!onTarget || !SplitHeight(at, placement))
                        return PositionFailure(at, placement, onTarget, together, saved, anchor.Actor);
                }
                else
                {
                    // Compare stable local coordinates, never the magnitude of the
                    // displacement from the scene. A coincident pair cannot split.
                    if (!together || !VerticalOnly(visible, placement) ||
                        (model.Position.Y == anchor.Actor.Position.Y && at.Position.Y != visible.Position.Y))
                        return PositionFailure(at, placement, onTarget, together, saved, anchor.Actor);
                    // Relative placement evidence only. No actor or absolute location data.
                    expected.LocalHeightNote ??= FormattableString.Invariant(
                        $"Settled height vs. scene: {model.Position.Y - placement.Position.Y:+0.000;-0.000;0.000}");
                }
            }
            else if (permitted && together && !onTarget && drawn is { } rendered &&
                     VerticalOnly(rendered, placement))
            {
                // First observation AFTER settling, independent of the first visible frame.
                // A second framework update must confirm it before any timeline access.
                expected.LocalPose = new(at, rendered);
                observe = true;
            }
            else if (permitted && onTarget && SplitHeight(at, placement) && expected.RevealHeight is { } earlier &&
                     ReadsBackAt(at, earlier, false) && drawn is { } targetModel)
                expected.LocalPose = new(at, targetModel);
            else if (onTarget && saved && ReadsBackAt(at, placement, false))
                expected.LocalPose = new(at, null);
            else
                return PositionFailure(at, placement, onTarget, together, saved, expected.RevealHeight);
        }
        else
        {
            if (!ReadsBackAt(at, placement, true)) return "facing changed";
            if (!ReadsBackAt(at, placement, false) &&
                (MathF.Abs(at.Rotation - placement.Rotation) > MathF.Tau + PlacementTolerance ||
                 !ReadsBackAt(backend.ReadDrawnPlacement(expected.Address), placement, true)))
                return "wrapped facing unconfirmed";
            if (local is { } prior && !ReadsBackAt(at, prior.Actor, true))
                return "position or facing changed from settled idle";
            expected.LocalPose ??= new(at, null);
        }
        return OwnershipMismatch(expected);
    }

    private static string PositionFailure(HumanActorPlacement at, HumanActorPlacement placement,
        bool onTarget, bool together, bool saved, HumanActorPlacement? sample)
    {
        var d = at.Position - placement.Position;
        var model = onTarget ? "on target" : together ? "with actor" : "unconfirmed";
        var status = sample == null ? "none" : ReadsBackAt(at, sample.Value, true) ? "stable" : "changed";
        var axis = d.X != 0 || d.Z != 0 ? "horizontal" : "vertical";
        var yaw = YawDifference(at.Rotation, placement.Rotation) > PlacementTolerance ? ", facing differs" : "";
        return FormattableString.Invariant($"position changed (XYZ delta {d.X:F3}, {d.Y:F3}, {d.Z:F3}, {axis}{yaw}, model {model}, origin {(saved ? "ok" : "unconfirmed")}, sample {status})");
    }

    // Only the synchronized human host can opt in. Placement comes exclusively
    // from its current verified target, never from an inferred floor height.
    internal bool RestoreSharedPlacement { get; init; }

    private bool AtRestoredPlacement(Actor live, HumanActorPlacement target) =>
        live.VerifiedPlacement == target && backend is IHumanPoseOrigin origin &&
        origin.ReadOrigin(live.Address) == target &&
        AtTarget(backend.ReadPlacement(live.Address), target) &&
        AtTarget(backend.ReadDrawnPlacement(live.Address), target) &&
        PoseIdentity(live) == null;

    private static bool AtTarget(HumanActorPlacement? read, HumanActorPlacement target) =>
        read is { } at && ReadsBackAt(at, target, true) &&
        ActorLimits.IsValidPosition(new(at.Position.X, at.Position.Y, at.Position.Z)) &&
        MathF.Abs(at.Rotation - target.Rotation) <= MathF.Tau + PlacementTolerance;

    private bool PrepareSharedPlacement(Actor live, HumanActorPlacement target, Func<bool> current,
        HumanPosePlayback player)
    {
        bool Fail(string why)
        {
            player.Refuse(why);
            return false;
        }

        if (!current()) return false;
        if (PoseRefusal(live, target, out bool observe) is { } refusal) return Fail(refusal);
        if (observe || live.VerifiedPlacement != target || backend is not IHumanPoseOrigin origin ||
            origin.ReadOrigin(live.Address) != target)
            return Fail("unconfirmed placement");
        if (live.LocalPose?.Model is not { } model || ReadsBackAt(model, target, true))
        {
            // Already aligned, including a small internal-only height difference.
            if (!AtTarget(backend.ReadDrawnPlacement(live.Address), target))
                return Fail("visible placement changed");
            if (!current()) return false;
            return PoseIdentity(live) == null || Fail("actor changed");
        }

        // Use the same game-thread writer as Move. The scheduler grants a
        // single progress step. Recheck after the grant and between native writes.
        if (!ActorLimits.IsValidPosition(new(target.Position.X, target.Position.Y, target.Position.Z)) ||
            StepGate is not { } gate) return Fail("placement restoration unavailable");
        if (!gate.Request(HumanStepClass.Progress)) return false;
        if (!current()) return false;
        if (PoseRefusal(live, target, out observe) is { } changed) return Fail(changed);
        if (observe || live.RestoredPlacement) return Fail("placement sample changed");
        if (!current()) return false;
        if (PoseIdentity(live) != null) return Fail("actor changed before restoration");
        live.RestoredPlacement = true;
        live.LocalHeightNote = null;
        if (Move(live, target, out _, current, model) is { } failed) return Fail(failed);
        if (!current() || PoseIdentity(live) != null || !AtRestoredPlacement(live, target))
            return Fail("model placement restoration failed");
        live.LocalPose = null;
        live.RevealHeight = null;
        player.SettleMove();
        return false;
    }

    internal Func<long> PoseClock { get; init; } = static () => Environment.TickCount64;

    private HumanPosePlayback? playback;
    public bool NeedsPose(string key) => actor is { Phase: HumanActorPhase.Visible } live &&
        (live.PoseGeneration != live.Reconfirmations || playback?.NeedsTick(key) == true);
    public string? PoseNotice => playback?.Notice;
    internal string? PoseHeightNote => actor?.LocalHeightNote;

    public void FollowPose(IHumanPosePort port, string key, HumanActorPlacement placement, Func<bool> current)
    {
        if (actor is not { Phase: HumanActorPhase.Visible, Plan: not null } live || Stop != null) return;
        if (live.PoseGeneration != live.Reconfirmations)
        {
            live.PoseGeneration = live.Reconfirmations;
            if (live.Reconfirmations == 0 || playback == null) playback = new HumanPosePlayback(PoseClock);
            else playback.Redrawn();
            playback.SettleDraw();
            try { SampleReveal(live, placement, current); }
            catch (Exception) { playback.Refuse("reveal check failed"); }
        }
        if (playback == null || !playback.NeedsTick(key)) return;
        playback.Tick(port, key, live.DrawObject, () =>
        {
            if (!current()) return HumanPosePlayback.Superseded;
            if (PoseRefusal(live, placement, out bool observe) is { } reason)
            {
                playback.Refuse(reason);
                return 0;
            }
            if (observe)
            {
                playback.WaitForAnchor();
                return HumanPosePlayback.Superseded;
            }
            return current() ? live.Address : HumanPosePlayback.Superseded;
        }, RestoreSharedPlacement && !live.RestoredPlacement
            ? () => PrepareSharedPlacement(live, placement, current, playback) : null);
    }
}

/// <summary>One instance per verified draw generation. Never retains a native address.</summary>
internal sealed class HumanPosePlayback(Func<long>? clock = null)
{
    private long Now => clock?.Invoke() ?? Environment.TickCount64;
    private bool attaching, settlingMove;
    private long settleUntil, observedFrom = -1;
    private string stage = "initial check";
    private string? fallback;

    // Observe the visible model before the host can verify or restore placement.
    // Still check the current timeline and ownership again at the time of a request.
    internal void SettleDraw()
    {
        if (stopped) return;
        attaching = true;
        settlingMove = false;
        settleUntil = Now + 1000;
        observedFrom = -1;
        Notice = "Waiting for the actor to settle.";
    }

    internal void SettleMove()
    {
        if (stopped) return;
        attaching = true;
        settlingMove = true;
        observedFrom = -1;
        settleUntil = Math.Max(settleUntil, Now + 150);
        Notice = "Waiting for movement to settle.";
    }

    internal void WaitForAnchor()
    {
        attaching = true;
        settleUntil = Now + 100;
        Notice = "Checking the settled position.";
    }

    private ushort active = 3;
    private string selected = HumanBodyPose.Idle;
    private bool locked, stopped, confirming, redraw, pending;
    internal static readonly nint Superseded = -1;
    internal void Redrawn()
    {
        redraw = true;
        observedFrom = -1;
    }
    internal string? Notice { get; private set; }
    internal bool NeedsTick(string key) => !stopped && (attaching || pending || redraw || confirming || observedFrom >= 0 || key != selected);

    internal void Refuse(string reason)
    {
        if (stopped) return;
        stopped = true;
        Notice = $"Pose paused locally ({stage}): {reason}.";
    }

    internal void Tick(IHumanPosePort port, string key, nint draw, Func<nint> owner, Func<bool>? preparePlacement = null)
    {
        if (!NeedsTick(key)) return;
        string? nextFallback = null;
        try
        {
            stage = redraw ? "redraw" : attaching ? (settlingMove ? "after move" : "initial idle") :
                confirming ? "verify play" : "before change";
            if (attaching && Now < settleUntil) return;
            if (!HumanBodyPose.IsKnown(key)) { Refuse("unknown pose"); return; }
            if (draw == 0) { Refuse("missing draw"); return; }
            if (port.Resolve(HumanBodyPose.Idle) != 3) { Refuse("idle unavailable"); return; }
            if (redraw)
            {
                var actor = owner();
                if (actor == Superseded) return;
                if (actor == 0) { Refuse("ownership check failed"); return; }
                var after = port.Read(actor, active);
                if (after.Draw != draw) { Refuse("draw changed"); return; }
                if (after.Normal && !after.Locked && after.Parameter == 0 && after.Override == 0)
                {
                    active = 3;
                    locked = false;
                }
                // A retained override is accepted only if the exact mode and value
                // that we set still match. Never adopt an external controller.
                pending = locked || active != 3;
                selected = HumanBodyPose.Idle;
                fallback = Notice = null;
                confirming = false;
                redraw = false;
            }
            // A request can be cancelled while observing idle, before any native change.
            if (observedFrom >= 0 && !attaching && !confirming && !pending && key == selected)
            {
                observedFrom = -1;
                Notice = fallback;
                return;
            }
            if (!Check(out var frame)) return;
            var clip = port.Resolve(key);
            if (clip == 0)
            {
                // Only a missing lookup can fall back. Keep the shared key selected
                // and resolve it again on redraw. A failed native write still stops.
                var posture = key switch
                {
                    "ground2" or "ground3" or "ground4" => "ground",
                    "chair2" or "chair3" or "chair4" or "chair5" => "chair",
                    "sleep2" or "sleep3" => "sleep",
                    _ => null
                };
                if (posture != null) clip = port.Resolve(posture);
                if (clip == 0)
                {
                    clip = port.Resolve(HumanBodyPose.Idle);
                    nextFallback = "Pose unavailable here. Using standing idle locally.";
                    if (clip != 3) { Refuse("idle fallback unavailable"); return; }
                }
                else
                {
                    nextFallback = posture switch
                    {
                        "chair" => "Pose unavailable here. Using Chair sit locally.",
                        "ground" => "Pose unavailable here. Using Ground sit locally.",
                        _ => "Pose unavailable here. Using Bed sleep locally."
                    };
                }
            }
            // Several semantic keys can share one local default. A matching
            // override alone cannot prove the timeline is still playing.
            if (!frame.Observed && !pending && (key == selected || clip == active || active == 3 && !locked))
            {
                // Wall time is independent of frame rate. Only observe, never replay.
                if (active != 3) confirming = true;
                long now = Now;
                if (observedFrom < 0) observedFrom = now;
                Notice = active == 3 ? "Waiting for standing idle." : "Waiting for pose confirmation.";
                if (now - observedFrom >= 3000)
                    Refuse($"timeline {active} absent, primary {frame.Primary}");
                return;
            }
            // A redraw may retain our lock and override but lose the clip.
            // In that case the pending replay must also wait for placement.
            // Ordinary moves and pose switches never recenter the actor.
            if (attaching && !settlingMove && preparePlacement != null && !preparePlacement()) return;
            // A speculative change cannot cancel confirmation of the previous play.
            if (frame.Observed)
            {
                Notice = fallback;
                attaching = confirming = false;
                observedFrom = -1;
            }
            if (!pending && key == selected) return;
            if (clip != active || pending)
            {
                if (clip == 3)
                {
                    if (active != 3 && !Write(PoseStep.Override, 0)) return;
                    if (locked && !Write(PoseStep.Unlock, 0)) return;
                }
                else
                {
                    if (!locked && !Write(PoseStep.Lock, 0)) return;
                    if (active != clip && !Write(PoseStep.Override, clip)) return;
                }
                if (!Write(PoseStep.Play, clip)) return;
            }
            else
            {
                fallback = Notice = nextFallback;
                selected = key;
            }
        }
        catch (Exception) { Refuse("game operation failed"); }

        bool Check(out BodyFrame frame)
        {
            frame = default;
            var address = owner();
            if (address == Superseded) return false;
            if (address == 0) { Refuse("ownership check failed"); return false; }
            var f = port.Read(address, active);
            if (f.Draw != draw) { Refuse("draw changed"); return false; }
            if (f.Parameter != 0) { Refuse($"mode {f.Mode}, parameter {f.Parameter}"); return false; }
            if (f.Locked != locked || f.Normal == locked)
            { Refuse($"mode {f.Mode}, expected {(locked ? "animation lock" : "normal")}"); return false; }
            var expected = active == 3 ? 0 : active;
            if (f.Override != expected)
            { Refuse($"override {f.Override}, expected {expected}"); return false; }
            frame = f;
            return true;
        }

        bool Write(PoseStep step, ushort id)
        {
            stage = step switch
            {
                PoseStep.Lock => "before lock", PoseStep.Unlock => "before unlock",
                PoseStep.Override => "before override", _ => "before play"
            };
            if (!Check(out var before)) return false;
            if (step == PoseStep.Lock && active == 3 && !before.Observed)
            { Refuse("idle changed before lock"); return false; }
            var address = owner();
            if (address == Superseded) return false;
            if (address == 0) { Refuse("ownership check failed"); return false; }
            stage = step switch
            {
                PoseStep.Lock => "lock", PoseStep.Unlock => "unlock",
                PoseStep.Override => "override", _ => "play"
            };
            port.Apply(address, step, id);
            // A superseded read must never create a pending write on its own.
            attaching = false;
            observedFrom = -1;
            fallback = Notice = nextFallback;
            pending = step != PoseStep.Play;
            confirming = step == PoseStep.Play;
            if (confirming) selected = key;
            if (step == PoseStep.Lock) locked = true;
            if (step == PoseStep.Unlock) locked = false;
            if (step == PoseStep.Override) active = id == 0 ? (ushort)3 : id;
            return Check(out _);
        }
    }
}
