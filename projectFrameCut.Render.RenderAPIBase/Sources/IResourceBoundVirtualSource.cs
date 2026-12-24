using projectFrameCut.Render.RenderAPIBase.Resources;

namespace projectFrameCut.Render.RenderAPIBase.Sources;

/// <summary>
/// Marks a virtual source that binds to a resource record from the host's resource library.
/// </summary>
public interface IResourceBoundVirtualSource
{
    /// <summary>
    /// The resource kind (built-in <see cref="ProjectResourceKinds"/> or plugin-registered in
    /// <see cref="ProjectResourceKindRegistry"/>) consumed by this virtual source.
    /// </summary>
    string ResourceKind { get; }

    /// <summary>
    /// The resource binding associated with this virtual source instance.
    /// </summary>
    ProjectResourceBinding? BoundResource { get; set; }

    /// <summary>
    /// Optional resolved resource package populated by the host runtime before initialization.
    /// </summary>
    ProjectResourcePackageContent? ResourcePackage
    {
        get => null;
        set { }
    }
}
