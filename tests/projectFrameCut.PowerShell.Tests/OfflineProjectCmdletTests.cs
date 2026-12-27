namespace projectFrameCut.PowerShell.Tests;

[TestClass]
public sealed class OfflineProjectCmdletTests
{
    [TestMethod]
    public void ModuleManifestImportsAndExportsCoreCmdlets()
    {
        using var ps = new PowerShellTestSession();

        var commands = ps.Invoke("Get-Command -Module projectFrameCut.PowerShell")
            .Select(static item => item.Properties["Name"]?.Value?.ToString() ?? string.Empty)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string[] expected =
        [
            "Get-Project",
            "New-Project",
            "Rename-Project",
            "Remove-Project",
            "Get-ProjectTemplateVariable",
            "Connect-ProjectFrameCut",
            "Disconnect-ProjectFrameCut",
            "Get-ProjectInfo",
            "Save-Project",
            "Add-ProjectTrack",
            "Get-ProjectTrack",
            "Add-ProjectClip",
            "Get-ProjectClip",
            "Set-ProjectClip",
            "Remove-ProjectClip",
            "Add-ProjectSolidColorClip",
            "Add-ProjectEmptyVideoClip",
            "Start-ProjectBatch",
            "Complete-ProjectBatch",
            "Stop-ProjectBatch",
            "Get-ProjectHistory",
            "Undo-ProjectHistory",
            "Redo-ProjectHistory",
            "Get-ProjectSettings",
            "Set-ProjectSettings",
            "Get-ProjectAnnotation",
            "Add-ProjectAnnotation",
        ];

        foreach (var name in expected)
            Assert.IsTrue(commands.Contains(name), $"Expected exported cmdlet '{name}' was missing.");
    }

    [TestMethod]
    public void OfflineProjectCrudLifecycleWorksEndToEnd()
    {
        using var root = new TempProjectDirectory("pjfc-ps-offline");
        using var ps = new PowerShellTestSession();

        var created = ps.Invoke(
            "New-Project -ProjectRoot $root -Name 'Demo' -Width 1280 -Height 720 -FrameRate 30 -PassThru",
            new Dictionary<string, object?> { ["root"] = root.Path });

        Assert.AreEqual(1, created.Count);
        var project = created[0].BaseObject as OfflineProjectInfo;
        Assert.IsNotNull(project);
        Assert.IsTrue(project.IsValid);
        Assert.AreEqual("Demo", project.Name);
        Assert.AreEqual(1280, project.Width);
        Assert.AreEqual(720, project.Height);
        Assert.AreEqual(30u, project.FrameRate);
        Assert.IsTrue(Directory.Exists(project.Path));
        Assert.IsTrue(File.Exists(project.ProjectFile));

        var listed = ps.Invoke(
            "Get-Project -ProjectRoot $root",
            new Dictionary<string, object?> { ["root"] = root.Path });
        Assert.AreEqual(1, listed.Count);
        var listedProject = listed[0].BaseObject as OfflineProjectInfo;
        Assert.IsNotNull(listedProject);
        Assert.AreEqual(project.ProjectId, listedProject.ProjectId);

        var single = ps.Invoke(
            "Get-Project -Project $path",
            new Dictionary<string, object?> { ["path"] = project.Path });
        Assert.AreEqual(1, single.Count);
        Assert.AreEqual(project.Path, ((OfflineProjectInfo)single[0].BaseObject).Path);

        var renamed = ps.Invoke(
            "Rename-Project -ProjectRoot $root -Project $path -NewName 'DemoRenamed' -PassThru",
            new Dictionary<string, object?> { ["root"] = root.Path, ["path"] = project.Path });
        Assert.AreEqual(1, renamed.Count);
        var renamedProject = (OfflineProjectInfo)renamed[0].BaseObject;
        Assert.AreEqual("DemoRenamed", renamedProject.Name);
        Assert.AreEqual(project.ProjectId, renamedProject.ProjectId);
        Assert.IsFalse(Directory.Exists(project.Path));
        Assert.IsTrue(Directory.Exists(renamedProject.Path));

        ps.Invoke(
            "Remove-Project -ProjectRoot $root -Project $path -WhatIf",
            new Dictionary<string, object?> { ["root"] = root.Path, ["path"] = renamedProject.Path });
        Assert.IsTrue(Directory.Exists(renamedProject.Path), "Remove-Project -WhatIf must not delete the project.");

        ps.Invoke(
            "Remove-Project -ProjectRoot $root -Project $path -Confirm:$false",
            new Dictionary<string, object?> { ["root"] = root.Path, ["path"] = renamedProject.Path });
        Assert.IsFalse(Directory.Exists(renamedProject.Path), "Remove-Project should delete the project directory.");
    }

    [TestMethod]
    public void OfflineTemplateVariablesAndCreationSubstituteValues()
    {
        using var root = new TempProjectDirectory("pjfc-ps-template");
        using var ps = new PowerShellTestSession();

        var templatePath = Path.Combine(root.Path, "template.json");
        File.WriteAllText(templatePath, """
        {
          "VariableDefinitions": {
            "width": {
              "Type": "Integer",
              "DefaultValue": 1920,
              "UserFriendlyName": "Width",
              "Description": "Output width in pixels"
            },
            "height": {
              "Type": "Integer",
              "DefaultValue": 1080,
              "UserFriendlyName": "Height"
            }
          },
          "Variables": {
            "fps": 60
          },
          "Project": {
            "RelativeWidth": "{{width}}",
            "RelativeHeight": "{{height}}",
            "TargetFrameRate": "{{fps}}"
          },
          "Draft": {
            "Clips": [],
            "SoundTracks": [],
            "Duration": 0
          }
        }
        """);

        var variables = ps.Invoke(
            "Get-ProjectTemplateVariable -Template $template",
            new Dictionary<string, object?> { ["template"] = templatePath });

        var variableNames = variables
            .Select(static item => ((ProjectTemplateVariableInfo)item.BaseObject).Name)
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        CollectionAssert.AreEqual(new[] { "fps", "height", "width" }, variableNames);

        var created = ps.Invoke(
            "New-Project -ProjectRoot $root -Name 'FromTemplate' -Template $template -Variables @{ width = 2560; height = 1440; fps = 24 } -PassThru",
            new Dictionary<string, object?> { ["root"] = root.Path, ["template"] = templatePath });

        Assert.AreEqual(1, created.Count);
        var project = (OfflineProjectInfo)created[0].BaseObject;
        Assert.IsTrue(project.IsValid);
        Assert.AreEqual("FromTemplate", project.Name);
        Assert.AreEqual(2560, project.Width);
        Assert.AreEqual(1440, project.Height);
        Assert.AreEqual(24u, project.FrameRate);
    }

    [TestMethod]
    public void GetProjectReturnsInvalidInfoOrErrorForMissingProject()
    {
        using var root = new TempProjectDirectory("pjfc-ps-missing");
        using var ps = new PowerShellTestSession();
        var missingPath = Path.Combine(root.Path, "DoesNotExist.pjfc");

        var errors = ps.InvokeExpectingErrors(
            "Get-Project -Project $path",
            new Dictionary<string, object?> { ["path"] = missingPath });

        // Either Get-Project writes an invalid OfflineProjectInfo or reports an error.
        if (errors.Count == 0)
        {
            var results = ps.Invoke(
                "Get-Project -Project $path",
                new Dictionary<string, object?> { ["path"] = missingPath });
            Assert.AreEqual(1, results.Count);
            var info = (OfflineProjectInfo)results[0].BaseObject;
            Assert.IsFalse(info.IsValid);
        }
    }
}
