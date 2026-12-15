using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class AppearanceDebugStateTests
{
    [Fact]
    public void StatusIsPublishedOnlyWhenThePanelRequestsItAndRequestsCoalesce()
    {
        var state = new AppearanceDebugState();
        Assert.False(state.TakeStatusRequest());
        state.RequestStatus();
        state.RequestStatus();
        Assert.True(state.TakeStatusRequest());
        Assert.False(state.TakeStatusRequest());
    }

    [Fact]
    public void TheFirstStopSurvivesHistoryRolloverAndLaterGenericRefusals()
    {
        var state = new AppearanceDebugState();
        const string first = "RSC HV-6 STOP at draw: no human draw object; deleted, slot empty yes.";
        state.Record(first);
        for (var i = 0; i < AppearanceDebugState.HistoryLimit + 5; i++) state.Record("event " + i);
        state.Record("RSC HV-6 shared human abcd1234 is not drawn: an earlier step stopped. Nothing was created.");
        var snapshot = state.Snapshot();
        Assert.Equal(AppearanceDebugState.HistoryLimit, snapshot.Lines.Count);
        Assert.DoesNotContain(snapshot.Lines, line => line.Text == first);
        Assert.Equal(first, snapshot.FirstStop?.Text);
        Assert.Contains(first, AppearanceDebugState.Report(snapshot, "SyncReady"));
    }

    [Fact]
    public void TheReportIncludesTheActualLatchedReasonEvenWithoutItsEarlierLog()
    {
        var state = new AppearanceDebugState();
        state.Publish("not drawn: 1", "placement: the placement did not read back", false, false, true);
        var report = AppearanceDebugState.Report(state.Snapshot(), "SyncReady");
        Assert.Contains("Shared STOP: placement: the placement did not read back", report);
        Assert.Contains("Connection: SyncReady", report);
    }

    [Fact]
    public void SuccessfulStatusLinesDoNotOverwriteTheLastRefusal()
    {
        var state = new AppearanceDebugState();
        const string refusal = "RSC HV-6 shared human abcd1234 is not drawn: deformer differs. Nothing was created.";
        state.Record(refusal);
        state.Record("RSC HV-6 status: None, cleanup failures 0.");
        Assert.Equal(refusal, state.Snapshot().LastProblem);
        Assert.Null(state.Snapshot().FirstStop);
    }

    [Fact]
    public void CleanupFailureIsRetainedAsTheFirstStop()
    {
        var state = new AppearanceDebugState();
        state.Record("RSC HV-6 CLEANUP FAILURE: state left.");
        state.Record("RSC HV-6 STOP at cleanup: later failure.");
        Assert.Equal("RSC HV-6 CLEANUP FAILURE: state left.", state.Snapshot().FirstStop?.Text);
    }

    [Fact]
    public void ReportsNormalizeClientClockOffsetsToUtc()
    {
        var state = new AppearanceDebugState(() => new DateTimeOffset(2026, 11, 14, 15, 51, 51, TimeSpan.FromHours(-6)));
        state.Record("RSC HV-6 visible");
        var snapshot = state.Snapshot();
        Assert.Equal(TimeSpan.Zero, Assert.Single(snapshot.Lines).Time.Offset);
        Assert.Contains("2026-11-14T21:51:51.0000000+00:00", AppearanceDebugState.Report(snapshot, "SyncReady"));
    }

    [Fact]
    public void UiSnapshotsCannotMutateTheStoredCatalogueOrHistory()
    {
        var state = new AppearanceDebugState();
        var input = new[] { new AppearanceDebugEntry("Rsc Two", 2, false), new AppearanceDebugEntry("Rsc One", 8, true) };
        state.Catalogue(input);
        state.Record("first event");
        var snapshot = state.Snapshot();
        input[1] = new("changed source", 0, false);
        ((AppearanceDebugEntry[])snapshot.Entries)[0] = new("changed snapshot", 0, false);
        ((AppearanceDebugLine[])snapshot.Lines)[0] = new(DateTimeOffset.MinValue, "changed snapshot");
        var next = state.Snapshot();
        Assert.Equal("Rsc One", next.Entries[0].Label);
        Assert.Equal("first event", Assert.Single(next.Lines).Text);
    }

    [Fact]
    public void EachSaveGetsItsOwnNonZeroTicketAndOnlyTheLastOutcomeIsKept()
    {
        // The UI matches an outcome to its own save by the ticket; another save's outcome carries another ticket.
        var state = new AppearanceDebugState();
        var first = state.NextSaveTicket();
        var second = state.NextSaveTicket();
        Assert.NotEqual(0, first);
        Assert.NotEqual(first, second);
        Assert.Null(state.Snapshot().LastSave);
        state.SaveEnded(first, true, "abcd1234", "Saved \"A\" (abcd1234) on this PC.");
        Assert.Equal(new AppearanceSaveOutcome(first, true, "abcd1234", "Saved \"A\" (abcd1234) on this PC."), state.Snapshot().LastSave);
        state.SaveEnded(second, false, "ignored", "RSC HV-5 capture refused: x. No entry was written.");
        var last = state.Snapshot().LastSave;
        Assert.Equal(second, last?.Ticket);
        Assert.False(last?.Saved);
        Assert.Null(last?.ShortId);
    }

    [Fact]
    public void ABc7SavesResultIsKeptWithItsOutcomeForTheSavedLooksPanel()
    {
        // The BC7 result reaches the UI with the outcome (a Release build no longer logs it at the
        // default level); a save without BC7 carries none.
        var state = new AppearanceDebugState();
        var ticket = state.NextSaveTicket();
        var bc7 = new AppearanceBc7Outcome("BC7: 10 texture(s) converted, 6 kept", "BC7: 10 texture(s) converted; 6 texture(s) kept as they are " +
            "(6 already compressed, 0 unsupported format or use, 0 invalid, 0 over a resource bound); 3 other file(s) unchanged");
        state.SaveEnded(ticket, true, "abcd1234", "Saved \"A\" (abcd1234) on this PC.", listed: true, bc7: bc7);
        Assert.Equal(bc7, state.Snapshot().LastSave?.Bc7);
        var plain = state.NextSaveTicket();
        state.SaveEnded(plain, true, "efgh5678", "Saved \"B\" (efgh5678) on this PC.", listed: true);
        Assert.Null(state.Snapshot().LastSave?.Bc7);
    }

    [Fact]
    public void AStepThatIsNotAUiSaveReportsNoOutcome()
    {
        var state = new AppearanceDebugState();
        state.SaveEnded(0, true, "abcd1234", "Saved.");
        Assert.Null(state.Snapshot().LastSave);
    }

    [Fact]
    public void TheStoreUseIsKeptFromTheLastListingThatReportedIt()
    {
        // Settings, Storage shows the saved looks' use from the last listing; nothing is read from disk to show it.
        var state = new AppearanceDebugState();
        Assert.Null(state.Snapshot().Usage);
        state.Catalogue([new AppearanceDebugEntry("Rsc One", 8, true, "abcd1234")], new AppearanceCatalogueUsage(1000, 2000));
        state.Catalogue([new AppearanceDebugEntry("Rsc One", 8, true, "abcd1234")]);
        Assert.Equal(new AppearanceCatalogueUsage(1000, 2000), state.Snapshot().Usage);
        state.Catalogue([], new AppearanceCatalogueUsage(0, 2000));
        Assert.Equal(new AppearanceCatalogueUsage(0, 2000), state.Snapshot().Usage);
    }

    [Fact]
    public void ASaveWhoseReloadFailedStaysSavedKeepsItsIdentityAndDoesNotCloseThePopup()
    {
        // The entry was written, but the reload after it failed, so the shown list is the earlier one.
        var state = new AppearanceDebugState();
        state.Catalogue([new AppearanceDebugEntry("Old", 2, false, "00000001")]);
        var ticket = state.NextSaveTicket();
        state.SaveEnded(ticket, true, "abcd1234", AppearanceSaveOutcome.SavedText("New", "abcd1234", listed: false), listed: false);
        var snapshot = state.Snapshot();
        Assert.Equal(AppearanceSaveStep.SavedNotListed, AppearanceDebugState.Step(ticket, snapshot));
        var outcome = Assert.IsType<AppearanceSaveOutcome>(snapshot.LastSave);
        Assert.True(outcome.Saved);
        Assert.False(outcome.Listed);
        Assert.Equal("abcd1234", outcome.ShortId);
        Assert.Contains(AppearanceSaveOutcome.ReloadUnavailable, outcome.Text);
        Assert.DoesNotContain("No entry was written", outcome.Text);
        // A reload that ran but whose list does not hold the new identity does not reveal it either.
        var second = state.NextSaveTicket();
        state.SaveEnded(second, true, "beef0002", AppearanceSaveOutcome.SavedText("Other", "beef0002", listed: true), listed: true);
        Assert.Equal(AppearanceSaveStep.SavedNotListed, AppearanceDebugState.Step(second, state.Snapshot()));
    }

    [Fact]
    public void ASaveThatWasListedIsRevealedOnlyWhenTheShownListHoldsIt()
    {
        var state = new AppearanceDebugState();
        var ticket = state.NextSaveTicket();
        state.Catalogue([new AppearanceDebugEntry("Old", 2, false, "00000001"), new AppearanceDebugEntry("New", 29, true, "abcd1234")]);
        state.SaveEnded(ticket, true, "abcd1234", AppearanceSaveOutcome.SavedText("New", "abcd1234", listed: true), listed: true);
        Assert.Equal(AppearanceSaveStep.Revealed, AppearanceDebugState.Step(ticket, state.Snapshot()));
        Assert.DoesNotContain(AppearanceSaveOutcome.ReloadUnavailable, state.Snapshot().LastSave!.Text);
    }

    [Fact]
    public void AnotherSavesOutcomeLeavesThisPopupWaiting()
    {
        var state = new AppearanceDebugState();
        var mine = state.NextSaveTicket();
        var other = state.NextSaveTicket();
        state.Catalogue([new AppearanceDebugEntry("New", 29, true, "abcd1234")]);
        Assert.Equal(AppearanceSaveStep.Waiting, AppearanceDebugState.Step(mine, state.Snapshot()));
        state.SaveEnded(other, true, "abcd1234", AppearanceSaveOutcome.SavedText("New", "abcd1234", listed: true), listed: true);
        Assert.Equal(AppearanceSaveStep.Waiting, AppearanceDebugState.Step(mine, state.Snapshot()));
        Assert.Equal(AppearanceSaveStep.Waiting, AppearanceDebugState.Step(0, state.Snapshot()));
        // Its own refusal is NotSaved; a refused save is never listed.
        state.SaveEnded(mine, false, "ignored", "RSC HV-5 capture refused: x. No entry was written.", listed: true);
        Assert.Equal(AppearanceSaveStep.NotSaved, AppearanceDebugState.Step(mine, state.Snapshot()));
        Assert.False(state.Snapshot().LastSave!.Listed);
    }

    [Fact]
    public void ThePopupShowsACaptureRefusalWithoutItsDiagnosticPrefix()
    {
        // U-T1-1: the popup's short text; the full line stays in the log and in "Last save:".
        Assert.Equal("That label is already used. No entry was written.",
            AppearanceSaveOutcome.PopupText(AppearanceSaveOutcome.CaptureRefusedPrefix + "that label is already used. No entry was written."));
        Assert.Equal("RSC HV-5 capture refused: that label is already used. No entry was written.",
            AppearanceSaveOutcome.CaptureRefusedPrefix + "that label is already used. No entry was written.");
        // Any other text, and a bare prefix, are shown unchanged.
        Assert.Equal("RSC HV-5 capture was cancelled.", AppearanceSaveOutcome.PopupText("RSC HV-5 capture was cancelled."));
        Assert.Equal(AppearanceSaveOutcome.CaptureRefusedPrefix, AppearanceSaveOutcome.PopupText(AppearanceSaveOutcome.CaptureRefusedPrefix));
    }

    [Theory]
    [InlineData("RSC HV-6 upload refused: one game path is unsupported. Nothing was uploaded.",
        "Could not upload the look. One game path is unsupported. Nothing was uploaded.")]
    [InlineData("RSC HV-5 capture refused: label in use.", "Could not save the look. Label in use.")]
    [InlineData("upload refused: sign in first.", "Could not upload the look. Sign in first.")]
    [InlineData("RSC HV-6 upload failed (TimeoutException). The result is unknown.",
        "Upload failed (TimeoutException). The result is unknown.")]
    [InlineData("Server reply mentions RSC HV-5 here", "Server reply mentions RSC HV-5 here")]
    public void LookMessagesKeepTheOutcomeAndRawDiagnosticsSeparate(string line, string expected)
    {
        var state = new AppearanceDebugState();
        state.Record(line);
        Assert.Equal(expected, UiText.LookMessage(line));
        Assert.Equal(line, Assert.Single(state.Snapshot().Lines).Text);
    }
}
