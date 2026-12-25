namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class CreateAndDraftPageFlowTests
{
    private static void CreateAndOpenProject(AppSession session, string projectName)
    {
        session.ClickByAutomationId("Nav_Create");

        var resolutionText = AppSession.GetElementText(session.FindByAutomationId("Create_PreviewResolutionLabel"));
        StringAssert.Contains(resolutionText, "1920");

        var aspectRatioText = AppSession.GetElementText(session.FindByAutomationId("Create_PreviewAspectRatioLabel"));
        StringAssert.Contains(aspectRatioText, "16:9");

        session.SetTextByAutomationId("Create_ProjectNameEntry", projectName);
        session.ClickByAutomationId("Create_SubmitButton");

        Assert.IsNotNull(session.FindByAutomationId("Draft_PlayPauseButton", TimeSpan.FromSeconds(45)));
    }

    [TestMethod]
    public void CreateProject_OpensDraftPageAndPersistsProjectDirectory()
    {
        using var session = AppSession.Launch();
        const string projectName = "UIAutoTest_Create";

        CreateAndOpenProject(session, projectName);

        Assert.IsNotNull(session.FindByAutomationId("Draft_PlayheadLabel"));
        Assert.IsNotNull(session.FindByAutomationId("Draft_ZoomInButton"));
        Assert.IsNotNull(session.FindByAutomationId("Draft_ZoomOutButton"));
        Assert.IsNotNull(session.FindByAutomationId("Draft_ZoomResetButton"));
        Assert.IsNotNull(session.FindByAutomationId("Draft_AddTrackButton"));

        var projectFile = Path.Combine(session.UserDataDirectory, "My Drafts", $"{projectName}.pjfc", "project.pjfc");
        Assert.IsTrue(File.Exists(projectFile), $"Expected persisted project file at '{projectFile}'.");
    }

    [TestMethod]
    public void DraftPage_TimelineZoomAddTrackAndPlayPause_StayResponsive()
    {
        using var session = AppSession.Launch();
        const string projectName = "UIAutoTest_DraftOps";

        CreateAndOpenProject(session, projectName);

        session.ClickByAutomationId("Draft_ZoomInButton");
        session.ClickByAutomationId("Draft_ZoomOutButton");
        session.ClickByAutomationId("Draft_ZoomResetButton");
        session.ClickByAutomationId("Draft_AddTrackButton");
        session.ClickByAutomationId("Draft_PlayPauseButton");
        Thread.Sleep(300);
        session.ClickByAutomationId("Draft_PlayPauseButton");

        Assert.IsNotNull(session.FindByAutomationId("Draft_PlayheadLabel"));
        Assert.IsFalse(session.HasExited, "Application process should remain alive after DraftPage timeline interactions.");
    }
}
