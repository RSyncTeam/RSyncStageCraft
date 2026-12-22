using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class FolderNavigationTests
{
    [Theory]
    [InlineData("My Scene 2", true)]
    [InlineData("客室.json", true)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("../other", false)]
    [InlineData(@"dir\file", false)]
    [InlineData("bad:name", false)]
    [InlineData("a. ", false)]
    [InlineData("con.json", false)]
    [InlineData("COM1.log", false)]
    [InlineData("LPT².json", false)]
    public void NewFolderAndFileNamesMustBeSingleComponents(string name, bool valid) =>
        Assert.Equal(valid, StorageFolderPicker.Leaf(name));

    [Fact]
    public void BreadcrumbsReachAllParentsInOrder()
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        var a = Path.Combine(root, "First");
        var b = Path.Combine(a, "Second");
        Assert.Equal(new[] { root, a, b }, StorageFolderPicker.Breadcrumbs(b));
    }

    private sealed class FakeSource : IStorageFolderSource
    {
        public bool Exists(string path) => true;
        public IReadOnlyList<string> Drives() => [];
        public IReadOnlyList<string> FoldersAt(string path) => [Path.Combine(path, "One"), Path.Combine(path, "Two")];
        IReadOnlyList<string> IStorageFolderSource.Folders(string path, int maximum, out bool truncated)
        {
            truncated = false;
            return FoldersAt(path);
        }
    }

    [Fact]
    public void SavingOffersSceneJsonInActiveSceneOnly()
    {
        var root = Path.GetFullPath("Storage");
        var scene = StorageFolderPicker.LayoutDirectory(root, Path.GetFullPath("Config"), root);
        Assert.Equal(Path.Combine(root, "Scene"), scene);
        Assert.Null(StorageFolderPicker.LayoutDirectory(root, root));
        Assert.Null(StorageFolderPicker.LayoutDirectory(root, Path.GetFullPath("Config"), Path.Combine(root, "Scene", "Pending")));
        using var picker = new StorageFolderPicker(new FakeSource(), _ => new(StoragePickerActionKind.File));
        picker.ProtectedPath = _ => true;
        picker.OpenLayout(true, () => scene);
        picker.Draw();
        Assert.Equal(Path.Combine(root, "Scene", "Scene.json"), picker.ChosenFile);
    }

    [Fact]
    public void ActiveSceneExceptionExpiresAndExternalBrowsingStillWorks()
    {
        var scene = Path.GetFullPath("Storage/Scene");
        var outside = Path.GetFullPath("Other");
        var action = new StoragePickerAction(StoragePickerActionKind.None);
        using var picker = new StorageFolderPicker(new FakeSource(), _ => action);
        picker.ProtectedPath = file => Path.GetDirectoryName(file) != outside;
        picker.OpenLayout(true, () => scene);
        picker.Draw();
        Assert.Equal(scene, picker.Current);
        scene = Path.GetFullPath("Second/Scene");
        action = new(StoragePickerActionKind.File);
        picker.KeepOpen();
        picker.Draw();
        Assert.Null(picker.ChosenFile);
        Assert.True(picker.IsOpen);
        // Even if the former storage root is now external, never silently save to the stale default.
        picker.ProtectedPath = _ => false;
        picker.KeepOpen();
        picker.Draw();
        Assert.Null(picker.ChosenFile);
        Assert.True(picker.IsOpen);
        action = new(StoragePickerActionKind.Enter, outside);
        picker.KeepOpen();
        picker.Draw();
        action = new(StoragePickerActionKind.File);
        picker.KeepOpen();
        picker.Draw();
        Assert.Equal(Path.Combine(outside, "Scene.json"), picker.ChosenFile);
    }

    [Fact]
    public void LayoutBrowserCreatesTheDefaultOnceAndReopensExistingJson()
    {
        var root = Directory.CreateTempSubdirectory("rsc-layout-");
        var folder = Path.Combine(root.FullName, "Scene");
        var file = Path.Combine(folder, "existing.json");
        try
        {
            // The real folder creator requires a Windows fixed drive.
            if (!OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
            using var picker = new StorageFolderPicker(new StorageFolderSource(), _ => default);
            picker.ProtectedPath = _ => true;
            picker.OpenLayout(true, () => folder);
            picker.Draw();
            Assert.Equal(folder, picker.Current);
            File.WriteAllText(file, "{}");
            picker.OpenLayout(false, () => folder);
            picker.Draw();
            Assert.Equal(folder, picker.Current);
            Assert.Contains(file, picker.Files);
            Assert.Equal("{}", File.ReadAllText(file));
        }
        finally
        {
            File.Delete(file);
            if (Directory.Exists(folder)) Directory.Delete(folder);
            root.Delete();
        }
    }

    [Fact]
    public void PendingAddressCannotCreateInThePreviousDirectory()
    {
        using var picker = new StorageFolderPicker(new FakeSource(), _ => new(StoragePickerActionKind.Create));
        var folder = Path.GetFullPath(".");
        picker.Open(folder);
        picker.Draw();
        picker.KeepOpen();
        Assert.True(picker.CanCreate);
        picker.Address = Path.Combine(folder, "Different");
        Assert.False(picker.CanCreate);
        picker.Draw();
        Assert.Contains("Go", picker.ListError);
        Assert.Equal(folder, picker.Current);
    }

    [Fact]
    public void SearchClearsHiddenSelectionAndDoesNotChangeStorage()
    {
        var source = new FakeSource();
        var folder = Path.GetFullPath(".");
        using var picker = new StorageFolderPicker(source,
            p => new(StoragePickerActionKind.Select, p.Entries[0]));
        var generation = picker.Open(folder);
        picker.Draw();
        Assert.NotNull(picker.Selected);
        Assert.Same(picker.Visible, picker.Visible);
        picker.Filter = "tWo";
        picker.FilterChanged();
        Assert.Equal("Two", Path.GetFileName(Assert.Single(picker.Visible).Path));
        Assert.Null(picker.Selected);
        Assert.False(picker.TryTake(generation, out _));
        picker.Close();
        Assert.Empty(picker.Visible);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingAddressCannotConfirmTheOldTarget(bool layout)
    {
        var folder = Path.GetFullPath(".");
        var first = true;
        using var picker = new StorageFolderPicker(new FakeSource(), _ =>
        {
            if (first) { first = false; return new(StoragePickerActionKind.Enter, folder); }
            return new(layout ? StoragePickerActionKind.File : StoragePickerActionKind.Choose);
        });
        var token = picker.Open(folder);
        if (layout) picker.OpenLayout(true);
        picker.ProtectedPath = _ => false;
        picker.Draw();
        picker.Address = Path.Combine(folder, "Changed");
        picker.KeepOpen();
        picker.Draw();
        Assert.True(picker.IsOpen);
        Assert.Contains("Go", picker.ListError);
        Assert.Null(picker.ChosenFile);
        Assert.False(picker.TryTake(token, out _));
    }

    [Fact]
    public void LayoutDoubleClickEntersOnlyTheSelectedFolderAndNeverTheNextRow()
    {
        var path = Path.GetFullPath(".");
        var choice = new StoragePickerAction(StoragePickerActionKind.Enter, path);
        using var picker = new StorageFolderPicker(new FakeSource(), _ => choice);
        picker.OpenLayout(false);
        picker.Draw();
        var child = picker.Entries[0];
        choice = picker.ActivateFolder(child, false);
        picker.KeepOpen();
        picker.Draw();
        Assert.Equal(child, picker.Selected);
        Assert.Equal(path, picker.Current);
        choice = picker.ActivateFolder(child, false);
        picker.KeepOpen();
        picker.Draw();
        Assert.Equal(child, picker.Selected);
        Assert.Equal(StoragePickerActionKind.Select, picker.ActivateFolder(picker.Entries[1], true).Kind);
        choice = picker.ActivateFolder(child, true);
        picker.KeepOpen();
        picker.Draw();
        Assert.Equal(child, picker.Current);
        Assert.Null(picker.Selected);
        Assert.Null(picker.ChosenFile);
    }
}
