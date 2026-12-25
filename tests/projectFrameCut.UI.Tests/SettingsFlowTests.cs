namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class SettingsFlowTests
{
    [TestMethod]
    public void Settings_NavigateAndInspectCategories()
    {
        using var session = AppSession.Launch();

        session.ClickByAutomationId("Nav_Settings");

        Assert.IsNotNull(session.FindByAutomationId("Settings_GeneralButton"));
        Assert.IsNotNull(session.FindByAutomationId("Settings_EditButton"));
        Assert.IsNotNull(session.FindByAutomationId("Settings_AboutButton"));

        var versionElement = session.FindByAutomationId("Settings_VersionLabel");
        var versionText = AppSession.GetElementText(versionElement);
        Assert.IsFalse(string.IsNullOrWhiteSpace(versionText), "Settings_VersionLabel text should not be empty.");
    }

    [TestMethod]
    public void Settings_OpenAboutPage_ShowsVersionAndRuntime()
    {
        using var session = AppSession.Launch();

        session.ClickByAutomationId("Nav_Settings");
        session.ClickByAutomationId("Settings_AboutButton");

        var appVersionText = AppSession.GetElementText(session.FindByAutomationId("About_AppVersionLabel"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(appVersionText), "About_AppVersionLabel text should not be empty.");

        var runtimeText = AppSession.GetElementText(session.FindByAutomationId("About_RuntimeVersionLabel"));
        StringAssert.Contains(runtimeText, ".NET");

        session.ClickByAutomationId("Nav_Home");
        Assert.IsNotNull(session.FindByAutomationId("Home_EmptyCreateButton"));
    }
}
