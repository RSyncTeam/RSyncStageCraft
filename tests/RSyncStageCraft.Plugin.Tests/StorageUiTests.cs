using RSyncStageCraft.Core.Storage;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Script the picker without ImGui. Folder reads must occur outside the window, and usage figures must stay
/// bound to the root that produced them.
/// </summary>
public sealed class StorageUiTests
{
    private const string Config = @"C:\Users\Owner\AppData\Roaming\XIVLauncher\pluginConfigs\RSyncStageCraft";

    /// <summary>A recorded file system: listed folders, folders that throw when read, and the reads made.</summary>
    private sealed class FakeFolders : IStorageFolderSource
    {
        internal Dictionary<string, string[]> Listed { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, Exception> Throws { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal string[] DriveList { get; set; } = [@"C:\", @"D:\"];
        internal Exception? DrivesThrow { get; set; }
        internal List<string> Reads { get; } = [];
        internal bool InsideView { get; set; }
        internal int ReadsInsideView { get; private set; }

        internal Exception? ExistsThrows { get; set; }

        public bool Exists(string path) => ExistsThrows is { } failed ? throw failed : Listed.ContainsKey(path) || Throws.ContainsKey(path);

        public IReadOnlyList<string> Drives()
        {
            Reads.Add("drives");
            if (InsideView)
                ReadsInsideView++;
            return DrivesThrow is { } failed ? throw failed : DriveList;
        }

        public IReadOnlyList<string> Folders(string path, int maximum, out bool truncated)
        {
            Reads.Add(path);
            if (InsideView)
                ReadsInsideView++;
            if (Throws.TryGetValue(path, out var failed))
                throw failed;
            truncated = Listed[path].Length > maximum;
            return Listed[path].Take(maximum).ToArray();
        }
    }

    /// <summary>A scripted window: the next actions it returns (None when empty), or an exception; it records each frame's state.</summary>
    private sealed class FakeView(FakeFolders folders)
    {
        internal Queue<StoragePickerAction> Actions { get; } = new();
        internal Exception? Throw { get; set; }
        internal int Frames { get; private set; }
        internal List<string?> Shown { get; } = [];

        internal StoragePickerAction Draw(StorageFolderPicker picker)
        {
            Frames++;
            Shown.Add(picker.Current);
            folders.InsideView = true;
            try
            {
                if (Throw is { } failed)
                    throw failed;
                return Actions.Count == 0 ? default : Actions.Dequeue();
            }
            finally
            {
                folders.InsideView = false;
            }
        }
    }

    private static (StorageFolderPicker Picker, FakeFolders Folders, FakeView View) NewPicker()
    {
        var folders = new FakeFolders();
        folders.Listed[@"C:\"] = [@"C:\Games", @"C:\RSyncStageCraft"];
        folders.Listed[@"C:\Games"] = [@"C:\Games\RSC"];
        folders.Listed[@"C:\Games\RSC"] = [];
        folders.Listed[@"C:\RSyncStageCraft"] = [];
        folders.Throws[@"C:\Private"] = new UnauthorizedAccessException(@"Access to C:\Private is denied.");
        var view = new FakeView(folders);
        return (new StorageFolderPicker(folders, view.Draw), folders, view);
    }

    private static StoragePickerAction Act(StoragePickerActionKind kind, string? path = null) => new(kind, path);

    [Fact]
    public void OpeningReadsNothingAndTheFirstReadIsMadeAtThePickersDrawBeforeItsWindow()
    {
        // No folder is read on the click (inside the main window), and no read is ever made
        // while the picker's window is being drawn.
        var (picker, folders, view) = NewPicker();
        using (picker)
        {
            var opened = picker.Open(@"C:\Games\RSC\not-yet");
            Assert.True(opened > 0);
            Assert.Empty(folders.Reads);
            picker.Draw();
            Assert.Equal(new[] { @"C:\Games\RSC" }, folders.Reads);
            Assert.Equal(@"C:\Games\RSC", Assert.Single(view.Shown));
            Assert.Equal(0, folders.ReadsInsideView);
        }
    }

    [Fact]
    public void AnUnreadableStartFallsBackToTheDefaultsDriveThenTheDrives()
    {
        var (picker, folders, _) = NewPicker();
        using (picker)
        {
            picker.Open(@"C:\Private\Looks");
            picker.Draw();
            Assert.Equal(new[] { @"C:\Private", @"C:\" }, folders.Reads);
            Assert.Equal(@"C:\", picker.Current);
            // The folder that could not be read stays a visible line after the fallback.
            Assert.NotNull(picker.ListError);
            Assert.Contains(nameof(UnauthorizedAccessException), picker.ListError, StringComparison.Ordinal);
            Assert.EndsWith(StorageFolderPicker.ShowingNext, picker.ListError, StringComparison.Ordinal);

            folders.Throws[@"C:\"] = new IOException();
            picker.Open(@"C:\Private\Looks");
            picker.Draw();
            Assert.Null(picker.Current);
            Assert.Equal(new[] { @"C:\", @"D:\" }, picker.Entries);
            Assert.True(picker.IsOpen);
            Assert.Contains(nameof(UnauthorizedAccessException), picker.ListError, StringComparison.Ordinal);
            Assert.EndsWith(StorageFolderPicker.ShowingDrives, picker.ListError, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AStartFolderCheckThatThrowsFallsBackToTheDrivesAndSaysWhy()
    {
        // The start folders' own checks throw.
        var (picker, folders, _) = NewPicker();
        using (picker)
        {
            folders.ExistsThrows = new IOException();
            picker.Open(@"C:\Games");
            picker.Draw();
            Assert.True(picker.IsOpen);
            Assert.Null(picker.Current);
            Assert.Equal(new[] { @"C:\", @"D:\" }, picker.Entries);
            Assert.Contains(nameof(IOException), picker.ListError, StringComparison.Ordinal);
            Assert.EndsWith(StorageFolderPicker.ShowingDrives, picker.ListError, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ReopeningWhileOpenStartsAFreshPickerAndOnlyItDraws()
    {
        var (picker, folders, view) = NewPicker();
        using (picker)
        {
            var first = picker.Open(@"C:\");
            view.Actions.Enqueue(Act(StoragePickerActionKind.Select, @"C:\Games"));
            picker.Draw();
            picker.KeepOpen();
            view.Actions.Enqueue(Act(StoragePickerActionKind.Enter, @"C:\Private"));
            picker.Draw();
            Assert.Equal(@"C:\", picker.Current);
            Assert.NotNull(picker.ListError);

            var second = picker.Open(@"C:\Games\RSC");
            Assert.NotEqual(first, second);
            // Nothing of the first open is kept, and nothing is read until the next draw.
            Assert.Null(picker.Current);
            Assert.Null(picker.Selected);
            Assert.Null(picker.ListError);
            Assert.Empty(picker.Entries);
            var reads = folders.Reads.Count;
            picker.Draw();
            Assert.Equal(@"C:\Games\RSC", folders.Reads[reads]);
            Assert.Equal(@"C:\Games\RSC", picker.Current);
            Assert.Equal(3, view.Frames);
            Assert.False(picker.TryTake(first, out _));
        }
    }

    [Fact]
    public void WhenNothingCanBeReadTheWindowStillOpensAndSaysWhyWithoutAPath()
    {
        var (picker, folders, view) = NewPicker();
        using (picker)
        {
            folders.Throws[@"C:\"] = new UnauthorizedAccessException(@"Access to C:\ is denied.");
            folders.DrivesThrow = new IOException(@"D:\ is not ready.");
            picker.Open(@"C:\Private\Looks");
            picker.Draw();
            Assert.True(picker.IsOpen);
            Assert.Equal(1, view.Frames);
            Assert.Empty(picker.Entries);
            Assert.NotNull(picker.ListError);
            Assert.Contains(nameof(IOException), picker.ListError, StringComparison.Ordinal);
            Assert.DoesNotContain(@":\", picker.ListError, StringComparison.Ordinal);
            picker.KeepOpen();
            view.Actions.Enqueue(Act(StoragePickerActionKind.Cancel));
            picker.Draw();
            Assert.False(picker.IsOpen);
        }
    }

    [Fact]
    public void AnUnreadableFolderIsAVisibleLineAndTheListingShownBeforeStays()
    {
        // The case that broke Dalamud's dialog: entering an inaccessible folder. The read is made after the window has ended.
        var (picker, folders, view) = NewPicker();
        using (picker)
        {
            picker.Open(@"C:\");
            picker.Draw();
            picker.KeepOpen();
            view.Actions.Enqueue(Act(StoragePickerActionKind.Enter, @"C:\Private"));
            picker.Draw();
            Assert.True(picker.IsOpen);
            Assert.Equal(@"C:\", picker.Current);
            Assert.Equal(new[] { @"C:\Games", @"C:\RSyncStageCraft" }, picker.Entries);
            Assert.Contains(nameof(UnauthorizedAccessException), picker.ListError, StringComparison.Ordinal);
            Assert.DoesNotContain("Private", picker.ListError, StringComparison.Ordinal);
            // A folder deleted since it was listed is the same.
            picker.KeepOpen();
            view.Actions.Enqueue(Act(StoragePickerActionKind.Enter, @"C:\Gone"));
            picker.Draw();
            Assert.Equal(@"C:\", picker.Current);
            Assert.Contains(nameof(DirectoryNotFoundException), picker.ListError, StringComparison.Ordinal);
            picker.KeepOpen();
            view.Actions.Enqueue(Act(StoragePickerActionKind.Enter, @"C:\Games"));
            picker.Draw();
            Assert.Equal(@"C:\Games", picker.Current);
            Assert.Null(picker.ListError);
            Assert.Equal(0, folders.ReadsInsideView);
        }
    }

    [Fact]
    public void UpDrivesRefreshAndSelectionMoveThroughTheCachedListing()
    {
        var (picker, folders, view) = NewPicker();
        using (picker)
        {
            picker.Open(@"C:\Games\RSC");
            picker.Draw();
            void Frame(StoragePickerAction action)
            {
                picker.KeepOpen();
                view.Actions.Enqueue(action);
                picker.Draw();
            }
            Frame(Act(StoragePickerActionKind.Up));
            Assert.Equal(@"C:\Games", picker.Current);
            Frame(Act(StoragePickerActionKind.Up));
            Assert.Equal(@"C:\", picker.Current);
            Frame(Act(StoragePickerActionKind.Up));
            Assert.Null(picker.Current);
            Assert.Equal(new[] { @"C:\", @"D:\" }, picker.Entries);
            Frame(Act(StoragePickerActionKind.Select, @"D:\"));
            Assert.Equal(@"D:\", picker.Target);
            Frame(Act(StoragePickerActionKind.Select, @"D:\"));
            Assert.Null(picker.Selected);
            Frame(Act(StoragePickerActionKind.Enter, @"C:\"));
            var reads = folders.Reads.Count;
            Frame(Act(StoragePickerActionKind.Refresh));
            Assert.Equal(reads + 1, folders.Reads.Count);
            Frame(Act(StoragePickerActionKind.Drives));
            Assert.Null(picker.Current);
            reads = folders.Reads.Count;
            Frame(default);
            Assert.Equal(reads, folders.Reads.Count);
            Assert.Equal(0, folders.ReadsInsideView);
        }
    }

    [Fact]
    public void AnUnexpectedWindowFailureClosesThePickerWithOneLineAndNoResult()
    {
        // The window ends its own scopes in finally blocks (StorageFolderPickerView); the picker only has to be dropped.
        var (picker, _, view) = NewPicker();
        using (picker)
        {
            var opened = picker.Open(null);
            view.Throw = new InvalidOperationException();
            picker.Draw();
            Assert.False(picker.IsOpen);
            Assert.Contains(nameof(InvalidOperationException), picker.Error, StringComparison.Ordinal);
            Assert.False(picker.TryTake(opened, out _));
            view.Throw = null;
            picker.KeepOpen();
            picker.Draw();
            Assert.Equal(1, view.Frames);
        }
    }

    [Fact]
    public void ACancelOrTheCloseButtonEndsThePickerWithNoResult()
    {
        var (picker, _, view) = NewPicker();
        using (picker)
        {
            var opened = picker.Open(@"C:\");
            view.Actions.Enqueue(Act(StoragePickerActionKind.Select, @"C:\Games"));
            picker.Draw();
            picker.KeepOpen();
            view.Actions.Enqueue(Act(StoragePickerActionKind.Cancel));
            picker.Draw();
            Assert.False(picker.IsOpen);
            Assert.False(picker.TryTake(opened, out _));
            Assert.Null(picker.Error);
        }
    }

    [Fact]
    public void AChosenFolderIsTakenOnceAndOnlyByTheOpenThatAskedForIt()
    {
        var (picker, _, view) = NewPicker();
        using (picker)
        {
            var opened = picker.Open(@"C:\");
            picker.Draw();
            Assert.False(picker.TryTake(opened, out _));
            picker.KeepOpen();
            view.Actions.Enqueue(Act(StoragePickerActionKind.Select, @"C:\Games"));
            picker.Draw();
            picker.KeepOpen();
            view.Actions.Enqueue(Act(StoragePickerActionKind.Choose));
            picker.Draw();
            Assert.False(picker.IsOpen);
            Assert.False(picker.TryTake(opened + 1, out _));
            Assert.True(picker.TryTake(opened, out var folder));
            Assert.Equal(@"C:\Games", folder);
            Assert.False(picker.TryTake(opened, out _));
        }
    }

    [Fact]
    public void UseThisFolderWithNothingSelectedChoosesTheShownFolderAndInTheDrivesNeedsASelection()
    {
        var (picker, _, view) = NewPicker();
        using (picker)
        {
            var opened = picker.Open(@"C:\Games");
            view.Actions.Enqueue(Act(StoragePickerActionKind.Choose));
            picker.Draw();
            Assert.True(picker.TryTake(opened, out var folder));
            Assert.Equal(@"C:\Games", folder);

            var again = picker.Open(null);
            picker.Draw();
            picker.KeepOpen();
            view.Actions.Enqueue(Act(StoragePickerActionKind.Drives));
            picker.Draw();
            picker.KeepOpen();
            view.Actions.Enqueue(Act(StoragePickerActionKind.Choose));
            picker.Draw();
            Assert.True(picker.IsOpen);
            Assert.NotNull(picker.ListError);
            Assert.False(picker.TryTake(again, out _));
        }
    }

    [Fact]
    public void ThePickerClosesWhenItsSectionWasNotDrawnInTheFrame()
    {
        // Another tab, the Storage header collapsed, or the main window closed: no KeepOpen in the frame.
        var (picker, _, view) = NewPicker();
        using (picker)
        {
            picker.Open(null);
            picker.Draw();
            Assert.Equal(1, view.Frames);
            picker.Draw();
            Assert.False(picker.IsOpen);
            Assert.Equal(1, view.Frames);
        }
    }

    [Fact]
    public void AChosenFolderNotTakenBeforeItsSectionClosesIsDropped()
    {
        // Choose, then the section is not drawn in the next frame (Settings closed), then the
        // section is shown again: the old folder is never taken.
        var (picker, _, view) = NewPicker();
        using (picker)
        {
            var opened = picker.Open(@"C:\Games");
            view.Actions.Enqueue(Act(StoragePickerActionKind.Choose));
            picker.Draw();
            Assert.False(picker.IsOpen);
            // The next frame: the section was not drawn, so nothing took the result.
            picker.Draw();
            // Later the section is drawn again with the same generation remembered.
            Assert.False(picker.TryTake(opened, out _));
        }
    }

    [Fact]
    public void AChosenFolderIsTakenInTheNextFrameItsSectionIsDrawn()
    {
        // The ordinary order (PluginUi): frame N draws the section, then the picker (choose); frame N+1 draws the section,
        // which takes the folder before the picker's draw.
        var (picker, _, view) = NewPicker();
        using (picker)
        {
            var opened = picker.Open(@"C:\Games");
            view.Actions.Enqueue(Act(StoragePickerActionKind.Choose));
            picker.Draw();
            Assert.True(picker.TryTake(opened, out var folder));
            Assert.Equal(@"C:\Games", folder);
            picker.Draw();
        }
    }

    [Fact]
    public void ALateResultOfAnEarlierOpenIsDroppedByTheNextOpen()
    {
        var (picker, _, view) = NewPicker();
        using (picker)
        {
            var first = picker.Open(@"C:\Games");
            view.Actions.Enqueue(Act(StoragePickerActionKind.Choose));
            picker.Draw();
            var second = picker.Open(null);
            Assert.NotEqual(first, second);
            Assert.False(picker.TryTake(first, out _));
            Assert.False(picker.TryTake(second, out _));
        }
    }

    [Fact]
    public void AnUnloadClosesThePickerDropsItsResultAndRefusesAnotherOpen()
    {
        var (picker, folders, view) = NewPicker();
        var opened = picker.Open(@"C:\Games");
        view.Actions.Enqueue(Act(StoragePickerActionKind.Choose));
        picker.Draw();
        picker.Dispose();
        Assert.False(picker.IsOpen);
        Assert.False(picker.TryTake(opened, out _));
        Assert.Equal(0, picker.Open(null));
        var reads = folders.Reads.Count;
        picker.KeepOpen();
        picker.Draw();
        Assert.Equal(reads, folders.Reads.Count);
        Assert.Equal(1, view.Frames);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void WhileThePickerIsOpenEveryPressIsClaimedFromTheGizmos(bool open, bool pressed, bool claimed) =>
        Assert.Equal(claimed, StorageFolderPicker.ClaimsPress(open, pressed));

    [Fact]
    public void ThePickerStartsAtTheDraftsNearestExistingFolderThenTheDefaultsDrive()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"D:\Games" };
        Assert.Equal(new[] { @"D:\Games", @"C:\" }, StorageFolderPicker.StartFolders(@"D:\Games\not-yet\deeper", existing.Contains).ToArray());
        // An invalid draft starts at the default's drive only.
        Assert.Equal(new[] { @"C:\" }, StorageFolderPicker.StartFolders("not a full path", existing.Contains).ToArray());
        Assert.Equal(new[] { @"C:\" }, StorageFolderPicker.StartFolders(null, existing.Contains).ToArray());
    }

    [Fact]
    public void TheRealSourceListsAFoldersSubfoldersSortedAndCapped()
    {
        var root = Directory.CreateTempSubdirectory("rsc-storage-ui-").FullName;
        try
        {
            foreach (var name in new[] { "b", "A", "c" })
                Directory.CreateDirectory(Path.Combine(root, name));
            File.WriteAllText(Path.Combine(root, "not-a-folder.txt"), string.Empty);
            var source = new StorageFolderSource();
            Assert.True(source.Exists(root));
            Assert.Equal(new[] { "A", "b", "c" }, source.Folders(root, 10, out var truncated).Select(Path.GetFileName).ToArray());
            Assert.False(truncated);
            Assert.Equal(2, source.Folders(root, 2, out truncated).Count);
            Assert.True(truncated);
            Assert.Throws<DirectoryNotFoundException>(() => source.Folders(Path.Combine(root, "missing"), 10, out _));
            // A folder that cannot be listed throws (and is shown as an error), never looks empty.
            Assert.False(StorageFolderSource.Listing.IgnoreInaccessible);
            Assert.False(StorageFolderSource.Listing.RecurseSubdirectories);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheDraftIsFilledFromTheRootInUseAndKeepsAnEdit()
    {
        var draft = new StorageRootDraft();
        draft.Observe(@"D:\RSC");
        Assert.Equal(@"D:\RSC", draft.Text);
        // Opening Settings again (the same root): an edit is kept, never replaced.
        draft.Text = @"E:\Elsewhere";
        draft.Observe(@"D:\RSC");
        Assert.Equal(@"E:\Elsewhere", draft.Text);
        // A switch elsewhere while the draft was edited: the edit is kept.
        draft.Observe(@"F:\Other");
        Assert.Equal(@"E:\Elsewhere", draft.Text);
        Assert.Equal(@"F:\Other", draft.FilledFrom);
        draft.Revert();
        draft.Observe(@"G:\Next");
        Assert.Equal(@"G:\Next", draft.Text);
        // The older default (no root): empty, with the hint shown instead.
        draft.Observe(null);
        Assert.Equal(string.Empty, draft.Text);
    }

    [Theory]
    [InlineData("", null, "Unchanged", null)]
    [InlineData(@"C:\RSC", @"C:\RSC\", "Unchanged", @"C:\RSC")]
    [InlineData(@"c:\rsc", @"C:\RSC", "Unchanged", @"C:\RSC")]
    [InlineData(@"D:\Looks", @"C:\RSC", "Ready", @"D:\Looks")]
    [InlineData(@"  D:\Looks\  ", @"C:\RSC", "Ready", @"D:\Looks")]
    [InlineData(@"D:\Looks", null, "Ready", @"D:\Looks")]
    [InlineData("   ", @"C:\RSC", "Invalid", null)]
    [InlineData(@"relative\folder", @"C:\RSC", "Invalid", null)]
    [InlineData(@"\\server\share\RSC", @"C:\RSC", "Invalid", null)]
    [InlineData(@"D:\Lo?ks", @"C:\RSC", "Invalid", null)]
    [InlineData(Config + @"\data", @"C:\RSC", "Invalid", null)]
    [InlineData(@"C:\Users\Owner\AppData", @"C:\RSC", "Invalid", null)]
    [InlineData(@"C:\RSC\inner", @"C:\RSC", "Invalid", null)]
    [InlineData(@"D:\", @"D:\RSC", "Invalid", null)]
    public void TheDraftsPerFrameCheckIsSyntacticAndOverlapOnly(string text, string? active, string expected, string? root)
    {
        // Not-yet-existing drives and folders are fine here: no file system call is made (the full check runs on the click).
        // (The state is named, as the test method is public and the enum internal.)
        var state = Enum.Parse<StorageDraftState>(expected);
        var check = StorageRootDraft.Check(text, active, Config);
        Assert.Equal(state, check.State);
        Assert.Equal(root, check.Root);
        Assert.Equal(state == StorageDraftState.Invalid, check.Refusal is not null);
    }

    [Fact]
    public void AnOverlapNamesWhatItOverlaps()
    {
        Assert.Equal(StorageRootDraft.OverlapsSettings, StorageRootDraft.Check(Config, @"C:\RSC", Config).Refusal);
        Assert.Equal(StorageRootDraft.OverlapsActive, StorageRootDraft.Check(@"C:\RSC\inner", @"C:\RSC", Config).Refusal);
        Assert.Equal("Enter a full path, starting with the drive.", StorageRootDraft.Check("folder", @"C:\RSC", Config).Refusal);
    }

    [Theory]
    [InlineData(true, @"D:\RSC", true)]
    [InlineData(true, null, true)]
    [InlineData(true, @"C:\RSyncStageCraft", false)]
    [InlineData(true, @"c:\rsyncstagecraft\", false)]
    [InlineData(false, @"D:\RSC", false)]
    public void RestoreDefaultIsOfferedOnlyAwayFromTheDefault(bool canChoose, string? active, bool offered)
    {
        Assert.Equal(@"C:\RSyncStageCraft", StorageRootDraft.DefaultRoot);
        Assert.Equal(offered, StorageRootDraft.OffersDefault(canChoose, active));
    }

    private static StorageDefaultConfirmation.Binding Shown(string? root = @"D:\RSC", string? catalogue = "cat-a", long? generation = 3,
        string draft = @"D:\RSC") => new(root, catalogue, generation, draft);

    [Fact]
    public void RestoreDefaultsFirstClickOnlyAsks()
    {
        // The first click arms the question; nothing else is changed by it (the draft and the data root
        // are the section's, and Arm touches neither), and Confirm is the only way on.
        var confirmation = new StorageDefaultConfirmation();
        Assert.False(confirmation.Armed);
        confirmation.Arm(Shown());
        Assert.True(confirmation.Armed);
        confirmation.Observe(Shown(), offered: true, idle: true);
        Assert.True(confirmation.Armed);
        Assert.True(confirmation.TryConfirm(Shown(), offered: true, idle: true));
        // Confirm is used once: a second press does nothing.
        Assert.False(confirmation.Armed);
        Assert.False(confirmation.TryConfirm(Shown(), offered: true, idle: true));
    }

    [Fact]
    public void RestoreDefaultsCancelKeepsEverythingAndConfirmAfterItDoesNothing()
    {
        var confirmation = new StorageDefaultConfirmation();
        confirmation.Arm(Shown());
        confirmation.Cancel();
        Assert.False(confirmation.Armed);
        Assert.False(confirmation.TryConfirm(Shown(), offered: true, idle: true));
    }

    // The theory's parameters are plain values: the binding type is internal to the plugin.
    [Theory]
    [InlineData("the data root changed", @"E:\Other", "cat-a", 3L, @"D:\RSC", true, true)]
    [InlineData("the data root became the older default", null, "cat-a", 3L, @"D:\RSC", true, true)]
    [InlineData("the catalogue id changed", @"D:\RSC", "cat-b", 3L, @"D:\RSC", true, true)]
    [InlineData("the generation changed", @"D:\RSC", "cat-a", 4L, @"D:\RSC", true, true)]
    [InlineData("the data root was released", @"D:\RSC", null, null, @"D:\RSC", true, true)]
    [InlineData("the draft was edited", @"D:\RSC", "cat-a", 3L, @"D:\RSC2", true, true)]
    [InlineData("Restore default is no longer offered", @"D:\RSC", "cat-a", 3L, @"D:\RSC", false, true)]
    [InlineData("a storage step started", @"D:\RSC", "cat-a", 3L, @"D:\RSC", true, false)]
    public void RestoreDefaultsQuestionIsDroppedWhenItIsStaleAndNeverComesBack(string why, string? root, string? catalogue, long? generation,
        string draft, bool offered, bool idle)
    {
        var now = new StorageDefaultConfirmation.Binding(root, catalogue, generation, draft);
        var confirmation = new StorageDefaultConfirmation();
        confirmation.Arm(Shown());
        Assert.False(confirmation.TryConfirm(now, offered, idle), why);
        Assert.False(confirmation.Armed, why);
        // Back to what was shown at the click: still dropped (a dropped question is never revived).
        Assert.False(confirmation.TryConfirm(Shown(), offered: true, idle: true), why);

        confirmation.Arm(Shown());
        confirmation.Observe(now, offered, idle);
        Assert.False(confirmation.Armed, why);
        confirmation.Observe(Shown(), offered: true, idle: true);
        Assert.False(confirmation.Armed, why);
    }

    [Fact]
    public void RestoreDefaultIsCheckedLikeAnyOtherFolder()
    {
        // It is applied through the same check, scan and switch; from a root inside it, the overlap refusal shows.
        Assert.Equal(new StorageDraftCheck(StorageDraftState.Ready, @"C:\RSyncStageCraft", null),
            StorageRootDraft.Check(StorageRootDraft.DefaultRoot, @"D:\RSC", Config));
        Assert.Equal(StorageDraftState.Invalid, StorageRootDraft.Check(StorageRootDraft.DefaultRoot, @"C:\RSyncStageCraft\Old", Config).State);
    }

    [Theory]
    [InlineData(StorageScanRetention.None, true)]
    [InlineData(StorageScanRetention.ThisProcess, false)]
    [InlineData(StorageScanRetention.OtherProcessRunning, false)]
    [InlineData(StorageScanRetention.Stale, false)]
    [InlineData(StorageScanRetention.Unreadable, false)]
    public void OnlyAPlainCompleteScanSwitchesWithoutASecondQuestion(StorageScanRetention retention, bool atOnce)
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        StorageScanResult Scan(bool complete = true) => new() { Complete = complete, Retention = retention, FinishedUtc = now };
        Assert.Equal(atOnce, StorageRootDraft.SwitchesWithoutAsking(Scan(), now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan(complete: false), now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { CatalogueIdUnreadable = true }, now));
        // The owner's own files (a hands-off folder), links and foreign files are confirmed.
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { HoldsOwnerContent = true }, now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { RecordedMode = StorageRootMode.HandsOff }, now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { LinkEntries = 1 }, now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { ForeignFiles = 1 }, now));
        // A managed root over its limit is trimmed right after the switch, so it asks; so do
        // saved looks with missing or unreadable files. A healthy existing catalogue alone asks nothing more.
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { CacheBytes = 2048, CacheLimitBytes = 1024 }, now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { CacheBytes = 1024, LeftoverTemporaryBytes = 1, CacheLimitBytes = 1024 }, now));
        Assert.Equal(atOnce, StorageRootDraft.SwitchesWithoutAsking(Scan() with { CacheBytes = 1024, CacheLimitBytes = 1024 }, now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { LooksWithMissingFiles = 1 }, now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { UnreadableLooks = 1 }, now));
        Assert.Equal(atOnce, StorageRootDraft.SwitchesWithoutAsking(
            Scan() with { CatalogueId = "catalogue-a", SavedLooks = 4, UsableLooks = 4, CacheEntries = 2, CacheBytes = 10, CacheLimitBytes = 1024 }, now));
        // Ask for confirmation before switching with a scan older than two minutes.
        Assert.Equal(atOnce, StorageRootDraft.SwitchesWithoutAsking(Scan(), now + StorageRootDraft.ScanAge));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan(), now + StorageRootDraft.ScanAge + TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(10, 11, false)]
    [InlineData(10, 10, false)]
    [InlineData(10, 12, true)]
    [InlineData(10, 500, true)]
    public void AScanResultIsDroppedWhenTheSectionMissedAFrame(int lastDrawn, int frame, bool missed) =>
        // Another tab, the Storage header collapsed or the main window closed drops the result,
        // so opening Settings later never starts a switch.
        Assert.Equal(missed, StorageRootDraft.MissedFrames(lastDrawn, frame));

    [Fact]
    public void TheSwitchLineNeverClaimsNothingWasDeleted()
    {
        // A managed root's own clean-up may remove files after the switch.
        var managed = StorageRootDraft.Switched(@"D:\RSC", handsOff: false);
        var handsOff = StorageRootDraft.Switched(@"D:\RSC", handsOff: true);
        foreach (var line in new[] { managed, handsOff })
        {
            Assert.DoesNotContain("deleted.", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("or deleted", line, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Nothing was moved or copied", line, StringComparison.Ordinal);
        }
        Assert.Contains("within their limit", managed, StringComparison.Ordinal);
        Assert.Contains("hands-off", handsOff, StringComparison.Ordinal);
        Assert.Contains("removes unused downloads above the limit", StorageRootDraft.TrimWarning, StringComparison.Ordinal);
    }

    [Fact]
    public void AManagedRootOverItsLimitOrNotKnownToBeWithinItWarnsOfTheTrim()
    {
        var plain = new StorageScanResult { Complete = true, CacheBytes = 10, CacheLimitBytes = 1024 };
        Assert.Null(StorageRootDraft.TrimNote(plain));
        Assert.Equal(StorageRootDraft.TrimWarning, StorageRootDraft.TrimNote(plain with { CacheBytes = 2048 }));
        Assert.Equal(StorageRootDraft.IncompleteTrimWarning, StorageRootDraft.TrimNote(plain with { Complete = false, RecordedMode = StorageRootMode.Managed }));
        // A hands-off root is never trimmed.
        Assert.Null(StorageRootDraft.TrimNote(plain with { CacheBytes = 2048, RecordedMode = StorageRootMode.HandsOff }));
    }

    [Fact]
    public void TheSavedLookUseIsShownOnlyAtTheRootCatalogueAndGenerationItWasListedAt()
    {
        var listedAt = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, 3, @"D:\RSC", "catalogue-a");
        var usage = new AppearanceCatalogueUsage(2048, 4096, listedAt);
        Assert.Equal("2 KiB of 4 KiB", StorageUsageText.SavedLooks(usage, listedAt with { }));
        // After a switch (or before any listing at this root) the earlier figures are never shown.
        Assert.Equal(StorageUsageText.NotListed, StorageUsageText.SavedLooks(usage, listedAt with { Generation = 4 }));
        Assert.Equal(StorageUsageText.NotListed, StorageUsageText.SavedLooks(usage, listedAt with { Root = @"E:\RSC" }));
        Assert.Equal(StorageUsageText.NotListed, StorageUsageText.SavedLooks(usage, listedAt with { CatalogueId = "catalogue-b" }));
        Assert.Equal(StorageUsageText.NotListed, StorageUsageText.SavedLooks(usage, null));
        Assert.Equal(StorageUsageText.NotListed, StorageUsageText.SavedLooks(usage with { Commit = null }, listedAt));
        Assert.Equal(StorageUsageText.NotListed, StorageUsageText.SavedLooks(null, listedAt));
        Assert.Equal("1 KiB of 2 KiB · 3 file(s)", StorageUsageText.DownloadCache(1024, 2048, 3));
    }
}
