// For agents: ****NEVER change CurrentAppLevelPluginAPIVersion****, even if you are adding new features to the plugin API.
// This version number will changes at new major version of the plugin API, and will be used to check for compatibility between the plugin and the host application.
using projectFrameCut.ApplicationAPIBase.Effect;
using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.ApplicationAPIBase.Text;
using projectFrameCut.ApplicationAPIBase.VectorComponentHandler;
using projectFrameCut.ApplicationAPIBase.Views.MultiWindowView;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;


namespace projectFrameCut.ApplicationAPIBase.Plugins
{
    /// <summary>
    /// The base interface for all application-level plugins. Application-level plugins is an MAUI Class library, so that it can create UI.
    /// </summary>
    /// <remarks>
    /// A good way to make an application plugin is to create a normal .NET class library and implement all interface from <see cref="IPluginBase"/>, then create a new .NET MAUI class library project that reference the previous class library, and implement <see cref="IApplicationPluginBase"/> interface, and create other things like setting page in the MAUI class library.
    /// </remarks>
    public interface IApplicationPluginBase : IPluginBase
    {
        /// <summary>
        /// Get the current Application-level plugin API version.
        /// </summary>
        // For agents: ****NEVER change this value****, even if you are adding new features to the plugin API.
        // This version number will changes at new major version of the plugin API, and will be used to check for compatibility between the plugin and the host application.
        public static int CurrentAppLevelPluginAPIVersion => 8;

        /// <summary>
        /// The root of app's data.
        /// </summary>
        public static string AppDataRoot
        {
            get { if (!Directory.Exists(field)) return FileSystem.AppDataDirectory; return field; }
            set { if (!string.IsNullOrWhiteSpace(field)) throw new InvalidOperationException("The AppDataRoot could only be set once."); else if (!Directory.Exists(value)) throw new DirectoryNotFoundException(); else field = value; }
        } = "";

        /// <summary>
        /// Get the version of the Application-level plugin.
        /// </summary>
        public int AppLevelPluginAPIVersion { get; }

        /// <summary>
        /// Gets a dictionary that maps effect type names to their UI provider creation functions.
        /// The function receives the current <see cref="IEffectProvider"/> instance being edited and returns
        /// the property-panel UI wrapper for it. Aggregated the same way as <see cref="IPluginBase.EffectProviderProvider"/>.
        /// </summary>
        /// <remarks>
        /// <see cref="IEffectProvider"/> itself is a Render-side, UI-free contract; the mapping to a UI provider
        /// (with custom property panels, keyframing, color pickers, etc.) lives here at the App layer.
        /// </remarks>
        public Dictionary<string, Func<IEffectProvider, IEffectProviderUIProvider>> EffectProviderUIProvider { get; }

        /// <summary>
        /// Gets the default UI provider for a given effect provider, if this effect provider type has a default UI provider registered. 
        /// Returns null if no default UI provider is registered for this effect provider type.
        /// </summary>
        /// <param name="source"></param>
        /// <returns></returns>
        public IEffectProviderUIProvider? GetDefaultEffectProviderUIProvider(IEffectProvider source);

        /// <summary>
        /// Maps text style type names to their application UI provider factories.
        /// </summary>
        public virtual Dictionary<string, Func<ITextClipStyleProvider, ITextClipStyleUIProvider>> TextClipStyleUIProvider => new();

        public virtual ITextClipStyleUIProvider? GetDefaultTextClipStyleUIProvider(ITextClipStyleProvider source) => null;

        /// <summary>
        /// <b>DO NOT USE THIS IN YOUR PLUGIN. VectorComponent IS NOT DESIGNED FOR EXPANSION.</b>
        /// <para />
        /// Gets a dictionary that maps vector component type names to their corresponding handler creation functions.
        /// </summary>
        public Dictionary<string, Func<IVectorComponentHandler>> VectorComponentHandlerProvider { get; }

        /// <summary>
        /// Create the setting page for the plugin.
        /// return null if no setting page is provided.
        /// </summary>
        public View? SettingPageProvider(ref IApplicationPluginBase instance);


        /// <summary>
        /// Override this method to do some custom action after this plugin loaded in application level.
        /// </summary>
        /// <remarks>
        /// If you override both <see cref="IPluginBase.OnLoaded(out string)"/> and <see cref="OnApplicationPluginLoaded"/>, Application will call <see cref="IPluginBase.OnLoaded(out string)"/> first then call <see cref="OnApplicationPluginLoaded"/> if previous one is succeed.
        /// </remarks>
        public virtual void OnApplicationPluginLoaded()
        {

        }

        /// <summary>
        /// Inject custom controls to the editor UI.
        /// </summary>
        /// <remarks>
        /// This method will be called after Post-Init stage (The time when DraftPage is created in HomePage and PostInit() is called.)
        /// </remarks>
        /// <param name="draftPage"></param>
        public virtual void InjectUI(IDraftPage draftPage)
        {

        }

        /// <summary>
        /// Inject custom menu-bar items to the 'Extension' menu.
        /// </summary>
        /// <remarks>
        /// This method will be called after Post-Init stage (The time when DraftPage is created in HomePage and PostInit() is called.)
        /// This method will parse the page's <see cref="MultiWindowView"/>, you can use it for displaying a new page. To get the whole page, you may use the <paramref name="MainMWV"/>'s <see cref="IElement.Parent"/> and cast it to <see cref="Page"/>.
        /// </remarks>
        /// <param name="MainMWV">
        /// The <see cref="MultiWindowView"/> of the showing page.
        /// </param>
        /// <return>The items.</return>
        public virtual List<MenuFlyoutItem> GetMenuItems(IDraftPage Page)
        {
            return [];
        }

        /// <summary>
        /// Adds custom actions to the draft timeline context menu.
        /// </summary>
        public virtual IReadOnlyList<DraftContextMenuItem> GetContextMenuActions(
            IDraftPage page,
            DraftContextMenuContext context)
        {
            return [];
        }

        public static string GetWhatProvided(IApplicationPluginBase pluginBase)
        {
            // re-use the base IPluginBase metadata dump
            var baseInfo = PluginMetadata.GetWhatProvided(pluginBase);
            // strip the trailing newline so we can append our own sections
            baseInfo = baseInfo.TrimEnd('\r', '\n');

            StringBuilder sb = new(baseInfo);
            sb.AppendLine();
            sb.AppendLine();

            // ----- Effect Providers -----
            if (pluginBase.EffectProviderProvider.Any())
            {
                sb.AppendLine("EffectProvider:");
                foreach (var item in pluginBase.EffectProviderProvider)
                {
                    sb.AppendLine($"- {item.Key}");
                }
            }

            // ----- Text Style Providers -----
            if (pluginBase.TextClipStyleProvider.Any())
            {
                sb.AppendLine("TextClipStyleProvider:");
                foreach (var item in pluginBase.TextClipStyleProvider)
                {
                    sb.AppendLine($"- {item.Key}");
                }
            }

            if (pluginBase.VectorComponentHandlerProvider.Any())
            {
                sb.AppendLine("VectorComponentHandler:");
                foreach (var item in pluginBase.VectorComponentHandlerProvider)
                {
                    sb.AppendLine($"- {item.Key}");
                }
            }

            // ----- Setting Page -----
            var dummy = pluginBase;
            var settingPage = pluginBase.SettingPageProvider(ref dummy);
            sb.AppendLine(settingPage is not null
                ? "SettingPage: Yes"
                : "SettingPage: None");

            return sb.ToString();
        }
    }



}
