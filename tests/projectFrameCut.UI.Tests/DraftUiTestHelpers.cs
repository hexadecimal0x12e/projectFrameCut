using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Keyboard = FlaUI.Core.Input.Keyboard;

namespace projectFrameCut.UI.Tests;

internal static class DraftUiTestHelpers
{
    public static void CreateAndOpenProject(AppSession session, string projectName)
    {
        session.ClickByAutomationId("Nav_Create");
        session.SetTextByAutomationId("Create_ProjectNameEntry", projectName);
        session.ClickByAutomationId("Create_SubmitButton");
        Assert.IsNotNull(session.FindByAutomationId("Draft_PlayPauseButton", TimeSpan.FromSeconds(45)));
    }

    public static void OpenCommandPanel(AppSession session)
    {
        var commandMenu = session.FindElementByNameInApp("命令", TimeSpan.FromSeconds(10));
        if (commandMenu is not null)
        {
            if (commandMenu.Patterns.ExpandCollapse.TryGetPattern(out var expand))
            {
                expand.Expand();
            }
            else
            {
                session.ActivateElement(commandMenu);
            }

            var commandPanelItem = session.FindElementByNameInApp("命令面板", TimeSpan.FromSeconds(10));
            Assert.IsNotNull(commandPanelItem, "Expected '命令面板' menu item under '命令' menu.");
            session.ActivateElement(commandPanelItem);
        }
        else
        {
            session.MainWindow.Focus();
            Keyboard.Press(VirtualKeyShort.F12);
            Keyboard.Release(VirtualKeyShort.F12);
            Wait.UntilInputIsProcessed();
        }

        Assert.IsNotNull(session.FindByAutomationId("CommandPanel_Search", TimeSpan.FromSeconds(10)));
    }

    public static void InvokeCommandByKeyPrefix(AppSession session, string keyPrefix, string? searchHint = null)
    {
        OpenCommandPanel(session);
        if (!string.IsNullOrWhiteSpace(searchHint))
        {
            session.SetTextByAutomationId("CommandPanel_Search", searchHint);
        }

        var invokeButton = session.FindByAutomationIdPrefix($"CommandPanel_Invoke_{keyPrefix}", TimeSpan.FromSeconds(10));
        session.ActivateElement(invokeButton);
        session.WaitUntilGoneByAutomationId("CommandPanel_Search", TimeSpan.FromSeconds(5));
    }

    public static void InvokeCommandById(AppSession session, string commandId, string? searchHint = null)
    {
        OpenCommandPanel(session);
        session.SetTextByAutomationId("CommandPanel_Search", searchHint ?? commandId);

        var invokeButton = session.FindByAutomationId($"CommandPanel_Invoke_{commandId}", TimeSpan.FromSeconds(10));
        session.ActivateElement(invokeButton);
        session.WaitUntilGoneByAutomationId("CommandPanel_Search", TimeSpan.FromSeconds(5));
    }

    public static void SelectAddClipTab(AppSession session, string tabTag)
    {
        if (session.TryFindByAutomationId("AddClip_TabView", TimeSpan.FromSeconds(2)) is null)
        {
            InvokeCommandById(session, "asset_panel");
        }

        session.ClickByAutomationId($"AddClip_TabView_Tab_{tabTag}_Label", TimeSpan.FromSeconds(10));
    }

    public static void ClickTrack0Lane(AppSession session, int offsetFromRight = 160)
    {
        var track0Header = session.TryFindByAutomationId("Draft_TrackHeader_0", TimeSpan.FromSeconds(3));
        if (track0Header is not null)
        {
            session.ClickAtPointFromRightEdge(track0Header, offsetFromRight: offsetFromRight);
            return;
        }

        var track0HeaderLabel = session.FindByAutomationId("Draft_TrackHeaderLabel_0", TimeSpan.FromSeconds(10));
        session.ClickAtPointFromRightEdge(track0HeaderLabel, offsetFromRight: offsetFromRight + 60);
    }

    public static FlaUI.Core.AutomationElements.AutomationElement AddEmptyVideoClipOnTrack0(AppSession session)
    {
        SelectAddClipTab(session, "Scratch");
        session.ClickByAutomationId("AddClip_EmptyVideoButton");
        Thread.Sleep(250);
        ClickTrack0Lane(session);
        return session.FindByAutomationIdPrefix("Draft_Clip_", TimeSpan.FromSeconds(10));
    }

    public static FlaUI.Core.AutomationElements.AutomationElement AddSolidColorClipOnTrack0(AppSession session)
    {
        SelectAddClipTab(session, "More");
        session.ClickByAutomationId("AddClip_SolidColorButton");

        var confirmButton = session.FindElementByNameInApp("确认", TimeSpan.FromSeconds(10));
        Assert.IsNotNull(confirmButton, "Expected color picker '确认' button after clicking AddClip_SolidColorButton.");
        session.ActivateElement(confirmButton);
        Thread.Sleep(250);
        ClickTrack0Lane(session);
        return session.FindByAutomationIdPrefix("Draft_Clip_", TimeSpan.FromSeconds(10));
    }
}
