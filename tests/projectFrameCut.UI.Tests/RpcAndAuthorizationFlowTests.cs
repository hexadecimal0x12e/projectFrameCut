namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class RpcAndAuthorizationFlowTests
{
    [TestMethod]
    public void SecuritySettings_ToggleAllowExternalRpc_PersistsPermissionFile()
    {
        using var session = AppSession.Launch();

        session.ClickByAutomationId("Nav_Settings");
        session.ClickByAutomationId("Settings_SecurityButton");

        var checkbox = session.FindByAutomationId("Security_ExternalRpcPipe_AllowExternalRPC-value", TimeSpan.FromSeconds(10));
        Assert.IsNotNull(checkbox);

        var initial = session.GetToggleStateByAutomationId("Security_ExternalRpcPipe_AllowExternalRPC-value") ?? true;
        session.ToggleByAutomationId("Security_ExternalRpcPipe_AllowExternalRPC-value", desiredState: !initial);
        Thread.Sleep(700); // PropertyPanelBuilder checkbox handler waits 350ms before firing.

        var permFile = Path.Combine(session.BasicDataDirectory, "ExternalRpcPipePermissions.json");
        Assert.IsTrue(File.Exists(permFile), $"Expected permission file '{permFile}' to be written.");
        var json = File.ReadAllText(permFile);
        StringAssert.Contains(json, $"\"Security_ExternalRpcPipe_AllowExternalRPC\":{(!initial).ToString().ToLowerInvariant()}");
    }

    [TestMethod]
    public void ExternalRpcRequest_DenyAndApproveDialogs_ReturnExpectedExitCodes()
    {
        using var session = AppSession.Launch(
            preLaunchSetup: (basicDir, _) =>
            {
                File.WriteAllText(
                    Path.Combine(basicDir, "ExternalRpcPipePermissions.json"),
                    """{"Security_ExternalRpcPipe_AllowExternalRPC":true,"SingleConnection":false}""");
            });

        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_RpcAuth");

        var requestDir = Path.Combine(session.BasicDataDirectory, "RpcRequest");
        Directory.CreateDirectory(requestDir);

        // 1. Spawn rpc_request and deny it
        using (var denyProc = session.StartCliProcess(
            $"rpc_request --name=UITestDenyApp --author=UITester --purpose=\"Deny test\" --wait --requestDir=\"{requestDir}\" --forceRouteToCLI"))
        {
            var denyStdOut = denyProc.StandardOutput.ReadToEndAsync();
            var denyStdErr = denyProc.StandardError.ReadToEndAsync();

            var dialogText = session.TryGetContentDialogText(TimeSpan.FromSeconds(25));
            if (dialogText is null)
            {
                session.CaptureScreenshot("rpc_deny_dialog_missing.png");
                var reqFiles = Directory.Exists(requestDir) ? string.Join(", ", Directory.GetFiles(requestDir)) : "<no dir>";
                var namedMatch = session.FindElementByNameInApp("UITestDenyApp", TimeSpan.FromSeconds(2));
                var matchInfo = namedMatch is null ? "none" : $"{namedMatch.ControlType}:{namedMatch.Name}";
                Assert.Fail(
                    $"Expected external RPC authorization dialog to appear. hasExited={denyProc.HasExited}, exitCode={(denyProc.HasExited ? denyProc.ExitCode.ToString() : "running")}, reqFiles=[{reqFiles}], namedMatch={matchInfo}, stdout={(denyStdOut.IsCompleted ? denyStdOut.Result : "<pending>")}, stderr={(denyStdErr.IsCompleted ? denyStdErr.Result : "<pending>")}");
            }
            StringAssert.Contains(dialogText, "UITestDenyApp");

            session.WaitForContentDialogButtonAndClick("SecondaryButton", TimeSpan.FromSeconds(10));
            Assert.IsTrue(denyProc.WaitForExit(15_000), "Denied rpc_request process should exit promptly.");
            Assert.AreEqual(3, denyProc.ExitCode, $"Expected exit code 3 when denied. stdout={denyStdOut.Result} stderr={denyStdErr.Result}");
        }

        // 2. Spawn rpc_request and approve it
        using (var approveProc = session.StartCliProcess(
            $"rpc_request --name=UITestApproveApp --author=UITester --purpose=\"Approve test\" --wait --requestDir=\"{requestDir}\" --forceRouteToCLI"))
        {
            var approveStdOut = approveProc.StandardOutput.ReadToEndAsync();
            var approveStdErr = approveProc.StandardError.ReadToEndAsync();

            var dialogText = session.TryGetContentDialogText(TimeSpan.FromSeconds(25));
            Assert.IsNotNull(
                dialogText,
                $"Expected second external RPC authorization dialog to appear. hasExited={approveProc.HasExited}, exitCode={(approveProc.HasExited ? approveProc.ExitCode.ToString() : "running")}, stdout={(approveStdOut.IsCompleted ? approveStdOut.Result : "<pending>")}, stderr={(approveStdErr.IsCompleted ? approveStdErr.Result : "<pending>")}");
            StringAssert.Contains(dialogText, "UITestApproveApp");

            session.WaitForContentDialogButtonAndClick("PrimaryButton", TimeSpan.FromSeconds(10));
            Assert.IsTrue(approveProc.WaitForExit(15_000), "Approved rpc_request process should exit promptly.");
            Assert.AreEqual(0, approveProc.ExitCode, $"Expected exit code 0 when approved. stdout={approveStdOut.Result} stderr={approveStdErr.Result}");

            var combinedOutput = approveStdOut.Result + Environment.NewLine + approveStdErr.Result;
            StringAssert.Contains(combinedOutput, "\"status\":\"success\"", "Approved rpc_request should report status=success.");
            StringAssert.Contains(combinedOutput, "\"RequestId\"", "Approved rpc_request should return connection info containing RequestId.");
            StringAssert.Contains(combinedOutput, "\"Token\"", "Approved rpc_request should return connection info containing Token.");
        }
    }
}
