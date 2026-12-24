using System.Text;
using projectFrameCut.Render.RenderAPIBase.Resources;

namespace SomePublisher;

public static class ExampleResourceKind
{
    public const string Kind = "SomePublisher.MyPlugin.examplePreset";
    public const string CategoryDirectory = "My ExamplePresets";
    public const string CanonicalPayloadPath = "preset.json";
    public const string DisplayNameKey = "ExamplePreset_Name";
    public const string DescriptionKey = "ExamplePreset_Description";

    /// <summary>
    /// Creates the descriptor registered by <see cref="MyPlugin"/>.
    /// To enable double-click / "Open" in <c>ResourcesPage</c>, supply an <c>OpenHandler</c>
    /// returning a <see cref="ProjectResourceOpenAction"/> whose executable path is relative
    /// to this plugin's installed package root, e.g.:
    /// <code>
    /// OpenHandler: ctx => new ProjectResourceOpenAction("tools/preset-viewer.exe", ["--open", ctx.Record.Name], Description: "Open preset viewer")
    /// </code>
    /// When <c>OpenHandler</c> is <c>null</c>, the host disables opening for this resource type.
    /// </summary>
    public static ProjectResourceKindDescriptor CreateDescriptor() => new(
        Kind: Kind,
        DisplayName: "Example Preset",
        Icon: "★",
        Description: "Custom preset resource provided by ExamplePlugin1.",
        CategoryDirectory: CategoryDirectory,
        DisplayNameKey: DisplayNameKey,
        DescriptionKey: DescriptionKey,
        PayloadSchema: 1,
        CanonicalPayloadPath: CanonicalPayloadPath,
        ImportExtensions: [".exppreset"],
        OpenHandler: null);

    public static byte[] BuildSamplePackage(string name, string description, string presetJson) =>
        ProjectResourcePackageIO.BuildPackage(
            kind: Kind,
            payloadSchema: 1,
            name: name,
            description: description,
            files: new Dictionary<string, byte[]>
            {
                [CanonicalPayloadPath] = Encoding.UTF8.GetBytes(presetJson)
            });
}
