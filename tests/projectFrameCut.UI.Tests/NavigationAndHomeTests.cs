namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class NavigationAndHomeTests
{
    [TestMethod]
    public void LaunchApp_LandsOnHomePage_ShowsNavigationAndEmptyState()
    {
        using var session = AppSession.Launch();

        Assert.IsNotNull(session.FindByAutomationId("MainNavView"));
        Assert.IsNotNull(session.FindByAutomationId("Nav_Home"));
        Assert.IsNotNull(session.FindByAutomationId("Nav_Create"));
        Assert.IsNotNull(session.FindByAutomationId("Nav_Settings"));
        Assert.IsNotNull(session.FindByAutomationId("Home_EmptyCreateButton"));
    }

    [TestMethod]
    public void HomePage_EmptyCreateButton_NavigatesToCreatePage()
    {
        using var session = AppSession.Launch();

        session.ClickByAutomationId("Home_EmptyCreateButton");

        Assert.IsNotNull(session.FindByAutomationId("Create_ProjectNameEntry"));
        Assert.IsNotNull(session.FindByAutomationId("Create_SubmitButton"));
    }
}
