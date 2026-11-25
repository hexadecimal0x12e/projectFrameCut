namespace projectFrameCut.Render.RenderAPIBase.VectorContent;

/// <summary>
/// Declares a vector component type that a plugin can provide.
/// </summary>
/// <param name="TypeName">The component type name used in serialized vector content.</param>
/// <param name="DisplayName">A literal display name, used when <paramref name="DisplayNameKey"/> cannot be resolved.</param>
/// <param name="Icon">The icon glyph (private-use font character).</param>
/// <param name="Description">A literal description, used when <paramref name="DescriptionKey"/> cannot be resolved.</param>
/// <param name="DisplayNameKey">The localization key for the display name.</param>
/// <param name="DescriptionKey">The localization key for the description.</param>
public sealed record VectorComponentCapability(
    string TypeName,
    string DisplayName,
    string Icon,
    string Description,
    string DisplayNameKey = "",
    string DescriptionKey = "");
