namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class DraftSettingsFlowTests
{
    [TestMethod]
    public void DraftSettings_SwitchTabsPopOutHistoryAndAddMultiOutput_Work()
    {
        using var session = AppSession.Launch();
        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_DraftSettings");

        // Open DraftSettingPage via Command Panel (Project -> Option)
        DraftUiTestHelpers.InvokeCommandByKeyPrefix(session, "menu:0/0/6:", "0/0/6");
        Assert.IsNotNull(session.FindByAutomationId("DraftSettings_TabView", TimeSpan.FromSeconds(10)));

        // General tab: toggle HDR setting if visible
        if (session.TryFindByAutomationId("enableHDR-value", TimeSpan.FromSeconds(3)) is not null)
        {
            session.ToggleByAutomationId("enableHDR-value");
            Thread.Sleep(450);
            session.ToggleByAutomationId("enableHDR-value");
        }

        // Switch through tabs
        session.ClickByAutomationId("DraftSettings_TabView_Tab_statistics_Label", TimeSpan.FromSeconds(10));
        session.ClickByAutomationId("DraftSettings_TabView_Tab_messages_Label", TimeSpan.FromSeconds(10));
        Assert.IsNotNull(session.FindByAutomationId("DraftSettings_Messages_RefreshButton", TimeSpan.FromSeconds(10)));

        session.ClickByAutomationId("DraftSettings_TabView_Tab_assetFiles_Label", TimeSpan.FromSeconds(10));
        Assert.IsNotNull(session.FindByAutomationId("DraftSettings_AssetFiles_RefreshButton", TimeSpan.FromSeconds(10)));

        session.ClickByAutomationId("DraftSettings_TabView_Tab_externalSources_Label", TimeSpan.FromSeconds(10));
        Assert.IsNotNull(session.FindByAutomationId("DraftSettings_ExternalSources_RefreshButton", TimeSpan.FromSeconds(10)));

        // MultiOutput tab: add an output card
        session.ClickByAutomationId("DraftSettings_TabView_Tab_multiOutput_Label", TimeSpan.FromSeconds(10));
        session.ClickByAutomationId("DraftSettings_MultiOutput_AddButton", TimeSpan.FromSeconds(10));
        Assert.IsNotNull(session.FindByAutomationId("DraftSettings_MultiOutput_NameEntry", TimeSpan.FromSeconds(10)));
        Assert.IsNotNull(session.FindByAutomationId("DraftSettings_MultiOutput_SaveButton", TimeSpan.FromSeconds(10)));

        // Sessions tab (owner session)
        if (session.TryFindByAutomationId("DraftSettings_TabView_Tab_sessions_Label", TimeSpan.FromSeconds(3)) is not null)
        {
            session.ClickByAutomationId("DraftSettings_TabView_Tab_sessions_Label", TimeSpan.FromSeconds(5));
            Assert.IsNotNull(session.FindByAutomationId("DraftSettings_Sessions_SummaryLabel", TimeSpan.FromSeconds(10)));
            Assert.IsNotNull(session.FindByAutomationId("DraftSettings_Sessions_RefreshButton", TimeSpan.FromSeconds(5)));
        }

        // History tab: pop out into MultiWindowView
        session.ClickByAutomationId("DraftSettings_TabView_Tab_history_Label", TimeSpan.FromSeconds(10));
        session.ClickByAutomationId("DraftSettings_HistoryPopOutButton", TimeSpan.FromSeconds(10));
        Thread.Sleep(300);

        Assert.IsFalse(session.HasExited);
    }
}
