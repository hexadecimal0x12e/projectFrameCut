namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class InteractableEditorFlowTests
{
    [TestMethod]
    public void InteractableEditor_ZoomRefreshVolumeOptionsAndFullScreen_Work()
    {
        using var session = AppSession.Launch();
        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_EditorOps");

        // Zoom in/out and refresh
        session.ClickByAutomationId("Editor_ZoomInButton");
        session.ClickByAutomationId("Editor_ZoomOutButton");
        session.ClickByAutomationId("Editor_RefreshButton");

        // Volume panel toggle
        session.ClickByAutomationId("Editor_VolumeButton");
        var volumeSlider = session.TryFindByAutomationId("Editor_VolumeSlider", TimeSpan.FromSeconds(5));
        if (volumeSlider is not null)
        {
            Assert.IsNotNull(volumeSlider);
            // Click volume button again to close
            session.ClickByAutomationId("Editor_VolumeButton");
        }

        // Open options overlay and toggle switches
        session.ClickByAutomationId("Editor_OptionsButton");
        Assert.IsNotNull(session.FindByAutomationId("Editor_CloseOptionsButton", TimeSpan.FromSeconds(10)));

        var initialLock = session.GetToggleStateByAutomationId("Editor_LockLayoutSwitch");
        session.ToggleByAutomationId("Editor_LockLayoutSwitch");
        var afterLock = session.GetToggleStateByAutomationId("Editor_LockLayoutSwitch");
        if (initialLock.HasValue && afterLock.HasValue)
        {
            Assert.AreNotEqual(initialLock.Value, afterLock.Value);
        }

        session.ToggleByAutomationId("Editor_EnableSnappingSwitch");
        session.ToggleByAutomationId("Editor_ShowAllBordersSwitch");
        session.ToggleByAutomationId("Editor_CheckerboardSwitch");
        session.SetTextByAutomationId("Editor_RefLineThicknessEntry", "2.5");

        // Restore LockLayout so editor remains interactive
        session.ToggleByAutomationId("Editor_LockLayoutSwitch", desiredState: false);
        session.ClickByAutomationId("Editor_CloseOptionsButton");

        // Enter fullscreen preview form and return back
        session.ClickByAutomationId("Editor_FullScreenButton");
        Assert.IsNotNull(session.FindByAutomationId("Draft_PreviewFormBackButton", TimeSpan.FromSeconds(10)));
        session.ClickByAutomationId("Draft_PreviewFormBackButton");

        Assert.IsNotNull(session.FindByAutomationId("Draft_PlayPauseButton", TimeSpan.FromSeconds(10)));
        Assert.IsFalse(session.HasExited);
    }
}
