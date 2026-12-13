#nullable enable
using System.IO;
using FoliCon.Modules.Connectors;
using FoliCon.ViewModels;

namespace FoliconTest;

public class CustomIconControlViewModelTests
{
    [Fact]
    public void SwitchingSourcesKeepsAssignmentsOnlyUnderTheSameParent()
    {
        var root = Path.Combine(Path.GetTempPath(), $"folicon-assignment-{Guid.NewGuid():N}");
        try
        {
            var first = Path.Combine(root, "first");
            var second = Path.Combine(root, "second");
            Directory.CreateDirectory(Path.Combine(first, "Books"));
            Directory.CreateDirectory(Path.Combine(second, "Books"));
            // Hold the catalog load while exercising the source and folder controls.
            var vm = new CustomIconControlViewModel { IsBusy = true, SelectedDirectory = first, UseIconPacks = true };
            var artwork = new ConnectorMedia(new MediaReference("icon-pack:fixture", "folder-icon", "books"),
                "Books", null, null, null, null);
            var assignment = Assert.Single(vm.IconPackAssignments);
            assignment.SetSelection(new CustomIconControlViewModel.AssignedIcon(artwork, new ConnectorRegistry()));

            Directory.CreateDirectory(Path.Combine(first, "Music"));
            vm.SelectedDirectory = first;
            Assert.Same(assignment, Assert.Single(vm.IconPackAssignments, row => row.FolderName == "Books"));
            Assert.Contains(vm.IconPackAssignments, row => row.FolderName == "Music" && !row.HasIcon);

            vm.UseIconPacks = false;
            vm.UseIconPacks = true;
            Assert.Same(assignment, Assert.Single(vm.IconPackAssignments, row => row.FolderName == "Books"));
            Assert.True(assignment.HasIcon);

            vm.UseIconPacks = false;
            vm.SelectedDirectory = second;
            vm.UseIconPacks = true;

            var secondAssignment = Assert.Single(vm.IconPackAssignments);
            Assert.NotSame(assignment, secondAssignment);
            Assert.False(secondAssignment.HasIcon);

            vm.SelectedDirectory = Path.Combine(root, "missing");
            Assert.Empty(vm.IconPackAssignments);
            Assert.Empty(vm.Directories);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void InitialState_IsCorrect()
    {
        var vm = new CustomIconControlViewModel();

        Assert.False(vm.IsBusy);
        Assert.False(vm.StopSearch);
        Assert.False(vm.IsUndoEnable);
        Assert.Equal(0, vm.Index);
        Assert.Equal(0, vm.TotalIcons);
        Assert.Empty(vm.Directories);
        Assert.Empty(vm.Icons);
        Assert.NotNull(vm.Apply);
        Assert.NotNull(vm.StopSearchCommand);
        Assert.NotNull(vm.UndoIcons);
        Assert.NotNull(vm.ClearFoldersCommand);
        Assert.NotNull(vm.ClearIconsCommand);
    }

    [Fact]
    public void IsUndoEnable_CanBeToggled()
    {
        var vm = new CustomIconControlViewModel();
        Assert.False(vm.IsUndoEnable);

        vm.IsUndoEnable = true;
        Assert.True(vm.IsUndoEnable);

        vm.IsUndoEnable = false;
        Assert.False(vm.IsUndoEnable);
    }

    [Fact]
    public void StopSearchCommand_SetsStopSearchFlag()
    {
        var vm = new CustomIconControlViewModel();
        Assert.False(vm.StopSearch);

        vm.StopSearchCommand.Execute();

        Assert.True(vm.StopSearch);
    }

    [Fact]
    public void OnDialogClosed_ExecutesWithoutException()
    {
        var vm = new CustomIconControlViewModel();
        var ex = Record.Exception(() => vm.OnDialogClosed());

        Assert.Null(ex);
    }

    [Fact]
    public void IsBusy_CanBeToggled()
    {
        var vm = new CustomIconControlViewModel();
        Assert.False(vm.IsBusy);

        vm.IsBusy = true;
        Assert.True(vm.IsBusy);

        vm.IsBusy = false;
        Assert.False(vm.IsBusy);
    }
}
