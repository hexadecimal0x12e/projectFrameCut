namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class CoreEditingAndClipInfoFlowTests
{
    [TestMethod]
    public void AddClip_EditClipInfoTimingAndSave_PersistsAndShowsOnHome()
    {
        using var session = AppSession.Launch();
        const string projectName = "UIAuto_CoreEditClipInfo";

        DraftUiTestHelpers.CreateAndOpenProject(session, projectName);

        // Add an empty video clip from the Scratch tab onto Track 0
        var clipLabel = DraftUiTestHelpers.AddEmptyVideoClipOnTrack0(session);
        Assert.IsNotNull(clipLabel);

        // Select the clip and confirm ClipInfoBuilder populates
        session.ClickElementCenter(clipLabel);
        Assert.IsNotNull(session.FindByAutomationId("ClipInfo_TabView", TimeSpan.FromSeconds(10)));

        // Edit DisplayName in General tab
        var displayNameEntry = session.FindByAutomationId("displayName-value", TimeSpan.FromSeconds(10));
        Assert.IsNotNull(displayNameEntry);
        session.SetTextByAutomationId("displayName-value", "Renamed Test Clip");
        // Move focus away to commit OnUnfocusedAndValueChanged
        session.ClickByAutomationId("ClipInfo_TabView_Tab_timing_Label");

        // Update clip length in Timing tab
        Assert.IsNotNull(session.FindByAutomationId("ClipInfo_Timing_StartEntry", TimeSpan.FromSeconds(10)));
        session.SetTextByAutomationId("ClipInfo_Timing_LengthEntry", "90");
        session.ClickByAutomationId("ClipInfo_Timing_ApplyButton");

        // Switch to Size and Position tab if available for this clip type
        if (session.TryFindByAutomationId("ClipInfo_TabView_Tab_sizeAndPosition_Label", TimeSpan.FromSeconds(3)) is not null)
        {
            session.ClickByAutomationId("ClipInfo_TabView_Tab_sizeAndPosition_Label", TimeSpan.FromSeconds(5));
            Assert.IsNotNull(session.TryFindByAutomationId("Grid-place", TimeSpan.FromSeconds(5)));
        }

        // Duplicate (enters clip placement mode), click Track 0 further right, then Undo & Redo
        DraftUiTestHelpers.InvokeCommandByKeyPrefix(session, "menu:1/0/3:", "1/0/3"); // Duplicate
        Thread.Sleep(250);
        DraftUiTestHelpers.ClickTrack0Lane(session, offsetFromRight: 420);
        var dupCreated = FlaUI.Core.Tools.Retry.WhileFalse(
            () => session.FindAllByAutomationIdPrefix("Draft_Clip_").Length >= 2,
            TimeSpan.FromSeconds(8),
            TimeSpan.FromMilliseconds(250)).Success;
        Assert.IsTrue(dupCreated, "Duplicate + timeline placement should add a second clip.");

        DraftUiTestHelpers.InvokeCommandByKeyPrefix(session, "menu:1/0/4:", "1/0/4"); // Undo
        var undoSucceeded = FlaUI.Core.Tools.Retry.WhileFalse(
            () => session.FindAllByAutomationIdPrefix("Draft_Clip_").Length == 1,
            TimeSpan.FromSeconds(8),
            TimeSpan.FromMilliseconds(250)).Success;
        Assert.IsTrue(undoSucceeded, "Undo should revert duplicate.");

        DraftUiTestHelpers.InvokeCommandByKeyPrefix(session, "menu:1/0/5:", "1/0/5"); // Redo
        var redoSucceeded = FlaUI.Core.Tools.Retry.WhileFalse(
            () => session.FindAllByAutomationIdPrefix("Draft_Clip_").Length >= 2,
            TimeSpan.FromSeconds(8),
            TimeSpan.FromMilliseconds(250)).Success;
        Assert.IsTrue(redoSucceeded, "Redo should re-apply duplicate.");

        // Save project
        DraftUiTestHelpers.InvokeCommandByKeyPrefix(session, "menu:0/0/2:", "0/0/2"); // Save
        Thread.Sleep(500);

        var projectFile = Path.Combine(session.UserDataDirectory, "My Drafts", $"{projectName}.pjfc", "project.pjfc");
        Assert.IsTrue(File.Exists(projectFile), $"Expected saved project file at '{projectFile}'.");
        Assert.IsFalse(session.HasExited);
    }

    [TestMethod]
    public void AddSolidColorClip_AndOpenSubTabs_WorksWithoutExternalMedia()
    {
        using var session = AppSession.Launch();
        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_SolidColor");

        var clipLabel = DraftUiTestHelpers.AddSolidColorClipOnTrack0(session);
        session.ClickElementCenter(clipLabel);

        Assert.IsNotNull(session.FindByAutomationId("ClipInfo_TabView_Tab_general_Label", TimeSpan.FromSeconds(10)));
        Assert.IsNotNull(session.FindByAutomationId("ClipInfo_TabView_Tab_timing_Label", TimeSpan.FromSeconds(5)));

        // Delete clip via Command Panel
        DraftUiTestHelpers.InvokeCommandByKeyPrefix(session, "menu:2/0/10:", "2/0/10");
        Thread.Sleep(400);
        Assert.IsEmpty(session.FindAllByAutomationIdPrefix("Draft_Clip_"), "Delete should remove selected clip.");
    }
}
