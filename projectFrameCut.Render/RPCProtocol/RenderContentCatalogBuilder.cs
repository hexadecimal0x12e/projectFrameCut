using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Render.Sources;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RPCProtocol;

/// <summary>
/// Builds the authoritative content catalog declared by the render backend.
/// The same builder is used in-process by the GUI so local and remote modes stay consistent.
/// </summary>
public static class RenderContentCatalogBuilder
{
    public static ContentCatalog Build()
    {
        var catalog = new ContentCatalog();
        BuildEffects(catalog);
        BuildVectorComponents(catalog);
        BuildTextStyles(catalog);
        BuildMasks(catalog);
        BuildPlugins(catalog);
        return catalog;
    }

    private static void BuildEffects(ContentCatalog catalog)
    {
        foreach (var (typeName, creator) in EffectHelper.EffectsProviderEnum)
        {
            try
            {
                var instance = creator();
                try
                {
                    var effect = instance.RestoreInstanceWithDefaultType();
                    catalog.Effects.Add(new EffectCapability
                    {
                        TypeName = typeName,
                        Name = effect.Name,
                        PluginId = effect.FromPlugin,
                        EffectType = effect.TypeOfEffect.ToString(),
                        Target = instance.Target.ToString(),
                        Description = effect.GetInfo().Description ?? string.Empty,
                        DisplayNameKey = "DisplayName_Effect_" + typeName,
                        DescriptionKey = "Description_Effect_" + typeName,
                        SupportedStages = instance.SupportedStages.Select(s => s.ToString()).ToList(),
                        Fields = instance.Fields.Values.Select(ToInstanceField).ToList()
                    });
                }
                finally
                {
                    if (instance is IDisposable disposable) disposable.Dispose();
                }
            }
            catch (Exception ex) { Logger.Log(ex, $"Describe effect capability {typeName}"); }
        }
    }

    private static void BuildVectorComponents(ContentCatalog catalog)
    {
        foreach (var plugin in PluginManager.LoadedPlugins.Values)
        {
            foreach (var capability in plugin.VectorComponentCapabilities)
            {
                catalog.VectorComponents.Add(new VectorCapability
                {
                    TypeName = capability.TypeName,
                    PluginId = plugin.PluginID,
                    DisplayName = capability.DisplayName,
                    Icon = capability.Icon,
                    Description = capability.Description,
                    DisplayNameKey = capability.DisplayNameKey,
                    DescriptionKey = capability.DescriptionKey
                });
            }
        }
    }

    private static void BuildTextStyles(ContentCatalog catalog)
    {
        foreach (var plugin in PluginManager.LoadedPlugins.Values)
        {
            foreach (var (typeName, creator) in plugin.TextClipStyleProvider)
            {
                try
                {
                    var provider = creator();
                    catalog.TextStyles.Add(new TextStyleCapability
                    {
                        TypeName = typeName,
                        PluginId = provider.FromPlugin,
                        DisplayName = typeName,
                        DisplayNameKey = "TextStyles_" + typeName,
                        DescriptionKey = "TextStyles_" + typeName + "_Description",
                        SampleText = provider.BasicText,
                        Fields = provider.SettableFields.Values.Select(ToField).ToList()
                    });
                }
                catch (Exception ex) { Logger.Log(ex, $"Describe text style capability {typeName}"); }
            }
        }
    }

    private static void BuildMasks(ContentCatalog catalog)
    {
        foreach (var mask in PluginManager.GetAvailableMaskSources())
        {
            if (mask is RemoteRpcMaskSource or ProjectExternalMaskSource) continue;
            try
            {
                catalog.Masks.Add(new MaskCapability
                {
                    TypeName = mask.TypeName,
                    DisplayName = mask.TypeName,
                    DisplayNameKey = "MaskSource_" + mask.TypeName,
                    DescriptionKey = "MaskSource_" + mask.TypeName + "_Description",
                    IsDeterministic = mask.IsDeterministic,
                    Fields = mask.Fields.Select(ToField).ToList()
                });
            }
            catch (Exception ex) { Logger.Log(ex, $"Describe mask capability {mask.TypeName}"); }
        }
    }

    private static void BuildPlugins(ContentCatalog catalog)
    {
        foreach (var plugin in PluginManager.LoadedPlugins.Values)
        {
            catalog.Plugins.Add(new PluginDescriptor
            {
                PluginId = plugin.PluginID,
                Name = plugin.Name,
                Version = plugin.Version?.ToString() ?? string.Empty
            });
        }
    }

    private static FieldCapability ToInstanceField(IEffectArgumentField field) => new()
    {
        Id = field.Id,
        TypeName = field.TypeName,
        FieldType = (int)field.FieldType,
        DefaultValue = field.DefaultValue ?? string.Empty,
        MinValue = field.MinValue ?? string.Empty,
        MaxValue = field.MaxValue ?? string.Empty,
        Remarks = field.Remarks ?? string.Empty,
        IsDynamic = field.IsDynamic,
        PresetOptions = field.PresetOptions?.ToList() ?? []
    };
    private static FieldCapability ToField(EffectArgumentFieldDescriptor field) => new()
    {
        Id = field.Id,
        TypeName = field.TypeName,
        FieldType = (int)field.FieldType,
        DefaultValue = field.DefaultValue ?? string.Empty,
        MinValue = field.MinValue ?? string.Empty,
        MaxValue = field.MaxValue ?? string.Empty,
        DisplayName = field.DisplayName ?? string.Empty,
        LocalizedNameKey = field.LocalizedNameKey ?? string.Empty,
        Remarks = field.Remarks ?? string.Empty,
        IsDynamic = field.IsDynamic,
        PresetOptions = field.PresetOptions?.ToList() ?? []
    };
}
