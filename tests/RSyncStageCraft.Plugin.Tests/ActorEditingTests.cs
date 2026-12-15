using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Ui;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The actor status dots (from the hosts' own per-object reports) and
/// the two-click delete's arming rules.
/// </summary>
public sealed class ActorEditingTests
{
    private static readonly RscObjectId First = new(new Guid("00000000-0000-0000-0000-0000000000a1"));
    private static readonly RscObjectId Second = new(new Guid("00000000-0000-0000-0000-0000000000a2"));
    private static readonly SceneLocation Here = new(132, null);
    private static readonly SceneLocation Elsewhere = new(133, null);
    private const long Session = 7;

    private static FurnitureUnsupportedReport Report(LocalObjectReportKind kind, string reason) =>
        new(First, "4242", null, reason, 1, kind);

    [Fact]
    public void ANonHumansDotFollowsTheDrawnCheckTheReportAndTheSuppression()
    {
        Assert.Equal(new ActorDot(ActorDotKind.Visible, ActorStatusDots.VisibleReason), ActorStatusDots.ForNonHuman(true, null, null));
        Assert.Equal(new ActorDot(ActorDotKind.Loading, ActorStatusDots.LoadingReason), ActorStatusDots.ForNonHuman(false, null, null));
        Assert.Equal(new ActorDot(ActorDotKind.Loading, "retrying"),
            ActorStatusDots.ForNonHuman(false, Report(LocalObjectReportKind.Retrying, "retrying"), null));
        Assert.Equal(new ActorDot(ActorDotKind.NotVisible, "unsupported"),
            ActorStatusDots.ForNonHuman(false, Report(LocalObjectReportKind.NotSupported, "unsupported"), null));
        Assert.Equal(new ActorDot(ActorDotKind.NotVisible, "failed"),
            ActorStatusDots.ForNonHuman(false, Report(LocalObjectReportKind.Failed, "failed"), null));
        // Hidden by this client's suppression is red with its notice, even while drawn.
        Assert.Equal(new ActorDot(ActorDotKind.NotVisible, "hidden"), ActorStatusDots.ForNonHuman(true, null, "hidden"));
    }

    [Fact]
    public void TheReportIsFoundForItsOwnObjectOnly()
    {
        var reports = new[] { Report(LocalObjectReportKind.Failed, "failed") };
        Assert.Same(reports[0], ActorStatusDots.ReportFor(reports, First));
        Assert.Null(ActorStatusDots.ReportFor(reports, Second));
        Assert.Null(ActorStatusDots.ReportFor(null, First));
    }

    // The expected dot is a name: ActorDotKind is internal and cannot be a public theory's parameter type.
    [Theory]
    [InlineData(HumanHostStatusKind.Visible, "Visible")]
    [InlineData(HumanHostStatusKind.Waiting, "Loading")]
    [InlineData(HumanHostStatusKind.Preparing, "Loading")]
    [InlineData(HumanHostStatusKind.Confirming, "Loading")]
    [InlineData(HumanHostStatusKind.Stopped, "NotVisible")]
    [InlineData(HumanHostStatusKind.Removed, "NotVisible")]
    public void AHumansDotFollowsTheHumanHostsStatusWithItsNotice(HumanHostStatusKind kind, string expectedName)
    {
        var expected = Enum.Parse<ActorDotKind>(expectedName);
        var status = new HumanHostObjectStatus(First, kind, "a reason");
        Assert.Equal(new ActorDot(expected, HumanHostStatus.Notice(status)), ActorStatusDots.ForHuman(status));
    }

    [Fact]
    public void AHumanWithoutAStatusIsLoading() =>
        Assert.Equal(new ActorDot(ActorDotKind.Loading, HumanHostStatus.Notice(null)), ActorStatusDots.ForHuman(null));

    [Fact]
    public void ConfirmDeleteStaysArmedOnlyForTheSameSelectionInTheSameScene()
    {
        var deletion = new ActorDeleteConfirmation();
        deletion.Arm(First, Here);
        deletion.Sync(First, Here);
        Assert.Equal(First, deletion.Armed);

        deletion.Sync(Second, Here);
        Assert.Null(deletion.Armed);

        deletion.Arm(First, Here);
        deletion.Sync(First, Elsewhere);
        Assert.Null(deletion.Armed);

        deletion.Arm(First, Here);
        deletion.Sync(null, Here);
        Assert.Null(deletion.Armed);

        deletion.Arm(First, Here);
        deletion.Disarm();
        Assert.Null(deletion.Armed);
    }

    [Fact]
    public void ASelectionChangeWhileTheEditorIsHiddenDisarmsConfirmDelete()
    {
        // Scene here, arm Delete on an actor, select furniture (or deselect), return to the actor.
        // Only the per-frame selection observation runs while the actor's editor is not drawn.
        var furniture = new RscObjectId(new Guid("00000000-0000-0000-0000-0000000000f1"));
        foreach (RscObjectId? other in new RscObjectId?[] { furniture, null })
        {
            var deletion = new ActorDeleteConfirmation();
            deletion.ObserveSelection(First, Here, targetHere: true, Session);
            deletion.Arm(First, Here);
            deletion.ObserveSelection(First, Here, targetHere: true, Session);
            Assert.Equal(First, deletion.Armed);

            deletion.ObserveSelection(other, Here, targetHere: true, Session);
            deletion.ObserveSelection(First, Here, targetHere: true, Session);
            Assert.Null(deletion.Armed);
            // The editor is drawn again for the same actor: it offers Delete, not Confirm delete.
            deletion.Sync(First, Here);
            Assert.Null(deletion.Armed);
        }
    }

    [Fact]
    public void ARemovedTargetDisarmsConfirmDeleteWhileTheCachedSelectionIsUnchanged()
    {
        // The actor (human or non-human) is removed while its editor is hidden; the gizmo's cached
        // id stays the same, and only the scene snapshot no longer holds it.
        var deletion = new ActorDeleteConfirmation();
        deletion.ObserveSelection(First, Here, targetHere: true, Session);
        deletion.Arm(First, Here);
        deletion.ObserveSelection(First, Here, targetHere: true, Session);
        Assert.Equal(First, deletion.Armed);

        deletion.ObserveSelection(First, Here, targetHere: false, Session);
        Assert.Null(deletion.Armed);
        // A same-id actor shown again later starts from Delete, not Confirm delete.
        deletion.ObserveSelection(First, Here, targetHere: true, Session);
        deletion.Sync(First, Here);
        Assert.Null(deletion.Armed);
    }

    [Fact]
    public void TheGizmoIsShownByDefault()
    {
        // Show gizmo starts on and only this UI state changes when it is toggled.
        var toggle = new GizmoToggle();
        Assert.True(toggle.Shown);
        toggle.Shown = false;
        Assert.False(toggle.Shown);
    }

    [Fact]
    public void ASceneChangeAloneDisarmsConfirmDeleteThroughTheObservation()
    {
        var deletion = new ActorDeleteConfirmation();
        deletion.Arm(First, Here);
        deletion.ObserveSelection(First, Elsewhere, targetHere: true, Session);
        Assert.Null(deletion.Armed);
    }

    [Fact]
    public void ASessionChangeDisarmsConfirmDeleteWhileTheTargetStaysSelectedAndHere()
    {
        // Object controls keeps the selection across a reconnect or another sign-in; a Confirm delete
        // armed on the earlier session never carries over to the new one.
        var deletion = new ActorDeleteConfirmation();
        deletion.ObserveSelection(First, Here, targetHere: true, Session);
        deletion.Arm(First, Here);
        deletion.ObserveSelection(First, Here, targetHere: true, Session);
        Assert.Equal(First, deletion.Armed);

        deletion.ObserveSelection(First, Here, targetHere: true, Session + 1);
        Assert.Null(deletion.Armed);
        deletion.Sync(First, Here);
        Assert.Null(deletion.Armed);

        // Dropping to no session (0) and back also disarms, and an unchanged session keeps an arm.
        deletion.Arm(First, Here);
        deletion.ObserveSelection(First, Here, targetHere: true, Session + 1);
        Assert.Equal(First, deletion.Armed);
        deletion.ObserveSelection(First, Here, targetHere: true, 0);
        Assert.Null(deletion.Armed);
    }
}
