using RSyncStageCraft.Core.Storage;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Storage UI r1 (Codex's transition brief): the folder picker's error
/// boundary and lifetime with a fake dialog (no ImGui), the root directory
/// draft and its per-frame check, "Restore default", the scan result that
/// switches without a second question, and the saved-look use bound to the
/// data root it was listed at.
/// </summary>
public sealed class StorageUiTests
{
    private const string Config = @"C:\Users\Owner\AppData\Roaming\XIVLauncher\pluginConfigs\RSyncStageCraft";

    /// <summary>A recorded folder dialog: what Draw returns or throws, and the folder it gives.</summary>
    private sealed class FakeDialog(string start) : IStorageFolderDialog
    {
        internal string Start { get; } = start;
        internal int Draws { get; private set; }
        internal int Hides { get; private set; }
        internal Func<bool> OnDraw { get; set; } = () => false;
        internal string? Folder { get; set; }

        public bool Draw()
        {
            Draws++;
            return OnDraw();
        }

        public string? Chosen() => Folder;

        public void Hide() => Hides++;
    }

    private sealed class Dialogs
    {
        internal List<FakeDialog> Created { get; } = [];
        internal Func<string, Exception?> Refuse { get; set; } = _ => null;

        internal IStorageFolderDialog Create(string start)
        {
            if (Refuse(start) is { } refusal)
                throw refusal;
            var dialog = new FakeDialog(start);
            Created.Add(dialog);
            return dialog;
        }
    }

    private static StorageFolderPicker Picker(Dialogs dialogs, params string[] starts) => new(_ => starts, dialogs.Create);

    [Fact]
    public void AnOpenThatFailsAtEveryStartFolderOpensNothingAndSaysWhyWithoutThePath()
    {
        // An inaccessible start folder: the dialog's constructor lists it and throws; the click is caught whole.
        var dialogs = new Dialogs { Refuse = start => new UnauthorizedAccessException("Access to " + start + " is denied.") };
        using var picker = Picker(dialogs, @"D:\Private", @"C:\");
        Assert.Equal(0, picker.Open(@"D:\Private\Looks"));
        Assert.False(picker.IsOpen);
        Assert.NotNull(picker.Error);
        Assert.Contains(nameof(UnauthorizedAccessException), picker.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Private", picker.Error, StringComparison.Ordinal);
        Assert.False(picker.TryTake(0, out _));
        picker.Draw();
        Assert.Empty(dialogs.Created);
    }

    [Fact]
    public void AnOpenFallsBackToTheNextStartFolder()
    {
        var dialogs = new Dialogs { Refuse = start => start == @"D:\Private" ? new IOException() : null };
        using var picker = Picker(dialogs, @"D:\Private", @"C:\");
        Assert.Equal(1, picker.Open(@"D:\Private\Looks"));
        Assert.True(picker.IsOpen);
        Assert.Null(picker.Error);
        Assert.Equal(@"C:\", Assert.Single(dialogs.Created).Start);
    }

    [Fact]
    public void AStartFolderListThatThrowsIsCaughtLikeAFailedOpen()
    {
        var dialogs = new Dialogs();
        using var picker = new StorageFolderPicker(_ => throw new PathTooLongException(), dialogs.Create);
        Assert.Equal(0, picker.Open("anything"));
        Assert.False(picker.IsOpen);
        Assert.Contains(nameof(PathTooLongException), picker.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ADrawFailureDiscardsTheDialogOnceAndLeavesNoResult()
    {
        // A navigation into an inaccessible folder throws inside the dialog's draw: the dialog is hidden and dropped, never
        // drawn again, and one line says so (the ImGui stack limitation is reported, not hidden: StorageFolderPicker).
        var dialogs = new Dialogs();
        using var picker = Picker(dialogs, @"C:\");
        var opened = picker.Open(null);
        var dialog = Assert.Single(dialogs.Created);
        dialog.OnDraw = () => throw new UnauthorizedAccessException();
        picker.Draw();
        Assert.False(picker.IsOpen);
        Assert.Equal(1, dialog.Hides);
        Assert.Contains(nameof(UnauthorizedAccessException), picker.Error, StringComparison.Ordinal);
        Assert.False(picker.TryTake(opened, out _));
        picker.KeepOpen();
        picker.Draw();
        Assert.Equal(1, dialog.Draws);
    }

    [Fact]
    public void ACancelOrACloseEndsTheDialogWithNoResult()
    {
        var dialogs = new Dialogs();
        using var picker = Picker(dialogs, @"C:\");
        var opened = picker.Open(@"C:\RSyncStageCraft");
        var dialog = Assert.Single(dialogs.Created);
        dialog.OnDraw = () => true;
        dialog.Folder = null;
        picker.Draw();
        Assert.False(picker.IsOpen);
        Assert.False(picker.TryTake(opened, out _));
        Assert.Null(picker.Error);
    }

    [Fact]
    public void AChosenFolderIsTakenOnceAndOnlyByTheOpenThatAskedForIt()
    {
        var dialogs = new Dialogs();
        using var picker = Picker(dialogs, @"C:\");
        var opened = picker.Open(null);
        var dialog = Assert.Single(dialogs.Created);
        // Still browsing: nothing yet.
        picker.Draw();
        Assert.True(picker.IsOpen);
        Assert.False(picker.TryTake(opened, out _));
        picker.KeepOpen();
        dialog.OnDraw = () => true;
        dialog.Folder = @"D:\Looks";
        picker.Draw();
        Assert.False(picker.IsOpen);
        Assert.False(picker.TryTake(opened + 1, out _));
        Assert.True(picker.TryTake(opened, out var folder));
        Assert.Equal(@"D:\Looks", folder);
        Assert.False(picker.TryTake(opened, out _));
    }

    [Fact]
    public void ThePickerClosesWhenItsSectionWasNotDrawnInTheFrame()
    {
        // Another tab, the Storage header collapsed, or the main window closed: no KeepOpen in the frame.
        var dialogs = new Dialogs();
        using var picker = Picker(dialogs, @"C:\");
        picker.Open(null);
        var dialog = Assert.Single(dialogs.Created);
        picker.Draw();
        Assert.Equal(1, dialog.Draws);
        picker.Draw();
        Assert.False(picker.IsOpen);
        Assert.Equal(1, dialog.Draws);
        Assert.Equal(1, dialog.Hides);
    }

    [Fact]
    public void ALateResultOfAnEarlierOpenIsDroppedByTheNextOpen()
    {
        var dialogs = new Dialogs();
        using var picker = Picker(dialogs, @"C:\");
        var first = picker.Open(null);
        dialogs.Created[0].OnDraw = () => true;
        dialogs.Created[0].Folder = @"D:\Earlier";
        picker.Draw();
        var second = picker.Open(null);
        Assert.NotEqual(first, second);
        Assert.False(picker.TryTake(first, out _));
        Assert.False(picker.TryTake(second, out _));
    }

    [Fact]
    public void ReopeningClosesTheOpenDialogFirst()
    {
        var dialogs = new Dialogs();
        using var picker = Picker(dialogs, @"C:\");
        picker.Open(null);
        picker.Open(null);
        Assert.Equal(2, dialogs.Created.Count);
        Assert.Equal(1, dialogs.Created[0].Hides);
        picker.Draw();
        Assert.Equal(0, dialogs.Created[0].Draws);
        Assert.Equal(1, dialogs.Created[1].Draws);
    }

    [Fact]
    public void AnUnloadClosesThePickerDropsItsResultAndRefusesAnotherOpen()
    {
        var dialogs = new Dialogs();
        var picker = Picker(dialogs, @"C:\");
        var opened = picker.Open(null);
        dialogs.Created[0].OnDraw = () => true;
        dialogs.Created[0].Folder = @"D:\Looks";
        picker.Dispose();
        Assert.False(picker.IsOpen);
        Assert.Equal(1, dialogs.Created[0].Hides);
        picker.Draw();
        Assert.Equal(0, dialogs.Created[0].Draws);
        Assert.False(picker.TryTake(opened, out _));
        Assert.Equal(0, picker.Open(null));
        Assert.Single(dialogs.Created);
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
        var existing = Directory.CreateTempSubdirectory("rsc-storage-ui-").FullName;
        try
        {
            var starts = StorageFolderPicker.StartFolders(Path.Combine(existing, "not-yet", "deeper")).ToArray();
            Assert.Equal(new[] { StorageLayout.Normalize(existing), @"C:\" }, starts);
            // An invalid draft starts at the default's drive only.
            Assert.Equal(new[] { @"C:\" }, StorageFolderPicker.StartFolders("not a full path").ToArray());
            Assert.Equal(new[] { @"C:\" }, StorageFolderPicker.StartFolders(null).ToArray());
        }
        finally
        {
            Directory.Delete(existing);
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
        // An untouched draft follows the new root.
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
        // Review of 4fdba9d, finding 3: the owner's own files (a hands-off folder), links and foreign files are confirmed.
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { HoldsOwnerContent = true }, now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { RecordedMode = StorageRootMode.HandsOff }, now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { LinkEntries = 1 }, now));
        Assert.False(StorageRootDraft.SwitchesWithoutAsking(Scan() with { ForeignFiles = 1 }, now));
        // Finding 2: a scan older than 2 minutes is never used for a switch without a question.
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
        // Review of 4fdba9d, finding 2: another tab, the Storage header collapsed or the main window closed drops the result,
        // so opening Settings later never starts a switch.
        Assert.Equal(missed, StorageRootDraft.MissedFrames(lastDrawn, frame));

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
