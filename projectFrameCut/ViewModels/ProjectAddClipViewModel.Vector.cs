using System.Collections.ObjectModel;
using System.Windows.Input;
using projectFrameCut.ApplicationAPIBase.VectorComponentHandler;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;

namespace projectFrameCut.ViewModels;

public partial class ProjectAddClipViewModel
{
    private readonly List<VectorComponentItemViewModel> vectorComponents = new();
    public ObservableCollection<VectorComponentItemViewModel> FilteredVectorComponents { get; } = new();

    internal static string RequiresServerPluginText
        => PluginManager.GetLocalizationItem("RemoteCapability_RequiresServerPlugin", "需要服务端插件支持");

    public async Task LoadVectorComponentsAsync()
    {
        if (!MainThread.IsMainThread)
        {
            await MainThread.InvokeOnMainThreadAsync(LoadVectorComponentsAsync);
            return;
        }
        var catalog = await RenderCapabilityCatalogService.GetAsync(_draftPage);
        var handlers = VectorComponentHandlerServices.GetAvailableHandlers();
        vectorComponents.Clear();
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (catalog is { VectorComponents.Count: > 0 })
        {
            foreach (var capability in catalog.VectorComponents)
            {
                IVectorComponentHandler? handler = null;
                if (handlers.TryGetValue(capability.TypeName, out var factory))
                {
                    try { handler = factory(); }
                    catch (Exception ex) { Log(ex, $"Create vector component handler {capability.TypeName}", this); }
                }
                used.Add(capability.TypeName);
                if (handler is not null && handler.IsNotVisibleInNewComponentSelector) continue;
                vectorComponents.Add(new VectorComponentItemViewModel(this, capability, handler));
            }
            if (!_draftPage.IsRemoteProject)
            {
                foreach (var (typeName, factory) in handlers)
                {
                    if (used.Contains(typeName)) continue;
                    try
                    {
                        var handler = factory();
                        if (!handler.IsNotVisibleInNewComponentSelector)
                            vectorComponents.Add(new VectorComponentItemViewModel(this, handler));
                    }
                    catch (Exception ex) { Log(ex, $"Load local vector component card {typeName}", this); }
                }
            }
        }
        else
        {
            foreach (var factory in handlers.Values)
            {
                try
                {
                    var handler = factory();
                    if (!handler.IsNotVisibleInNewComponentSelector)
                    {
                        vectorComponents.Add(new VectorComponentItemViewModel(this, handler));
                    }
                }
                catch (Exception ex)
                {
                    Log(ex, "Load vector component card", this);
                }
            }
        }
        FilterVectorComponents();
        Log($"Loaded {vectorComponents.Count} vector component cards.");
    }

    private void FilterVectorComponents()
    {
        FilteredVectorComponents.Clear();
        foreach (var item in vectorComponents)
        {
            if (string.IsNullOrWhiteSpace(SearchText) ||
                item.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                item.TypeName.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains(SearchText, StringComparison.OrdinalIgnoreCase))
                FilteredVectorComponents.Add(item);
        }
    }

    public void AddVectorComponent(IVectorComponent component)
    {
        uint duration = Math.Max(1u, SettingsManager.GetSettingAs<uint>("Edit_DefaultInfLengthClipLength", 300, 300));
        BeginTimelineClipPlacement((track, start) => VectorClipServices.AddClip(_draftPage, component, track, start, duration), name: component.Name);
        ClipAdded?.Invoke(this, EventArgs.Empty);
    }
}

public sealed class VectorComponentItemViewModel
{
    public string Name { get; }
    public string TypeName { get; }
    public string Icon { get; }
    public string Description { get; }
    public bool CanAdd { get; }
    public bool IsUnavailable => !CanAdd;
    public string UnavailableReason { get; } = "";
    public ICommand AddCommand { get; }

    public VectorComponentItemViewModel(ProjectAddClipViewModel parent, IVectorComponentHandler handler)
    {
        var display = handler.GetDisplayItem(Localized._LocaleId_);
        Name = string.IsNullOrWhiteSpace(display.DisplayName) ? handler.DisplayName : display.DisplayName;
        TypeName = handler.TypeName;
        Icon = string.IsNullOrWhiteSpace(display.Icon) ? handler.Icon : display.Icon;
        Description = display.Description;
        CanAdd = true;
        AddCommand = new Command(() =>
        {
            try
            {
                var component = handler.Create();
                component.Name = Name;
                parent.AddVectorComponent(component);
                Log($"Selected vector component {handler.FromPlugin}/{TypeName} for placement.");
            }
            catch (Exception ex)
            {
                Log(ex, "Create vector component", parent);
                parent._draftPage.SetStateFail(ex.Message);
            }
        });
    }

    public VectorComponentItemViewModel(ProjectAddClipViewModel parent, VectorCapability capability, IVectorComponentHandler? handler)
    {
        if (handler is null)
        {
            Name = Resolve(capability.DisplayNameKey, capability.DisplayName, capability.TypeName);
            TypeName = capability.TypeName;
            Icon = capability.Icon;
            Description = Resolve(capability.DescriptionKey, capability.Description, "");
            CanAdd = false;
            UnavailableReason = ProjectAddClipViewModel.RequiresServerPluginText;
            AddCommand = new Command(() => { }, () => false);
            return;
        }

        var display = handler.GetDisplayItem(Localized._LocaleId_);
        Name = Resolve(capability.DisplayNameKey, capability.DisplayName,
            string.IsNullOrWhiteSpace(display.DisplayName) ? handler.DisplayName : display.DisplayName);
        TypeName = capability.TypeName;
        Icon = string.IsNullOrWhiteSpace(capability.Icon)
            ? (string.IsNullOrWhiteSpace(display.Icon) ? handler.Icon : display.Icon)
            : capability.Icon;
        Description = Resolve(capability.DescriptionKey, capability.Description, display.Description);
        CanAdd = true;
        AddCommand = new Command(() =>
        {
            try
            {
                var component = handler.Create();
                component.Name = Name;
                parent.AddVectorComponent(component);
                Log($"Selected vector component {handler.FromPlugin}/{TypeName} for placement.");
            }
            catch (Exception ex)
            {
                Log(ex, "Create vector component", parent);
                parent._draftPage.SetStateFail(ex.Message);
            }
        });
    }

    private static string Resolve(string key, string fallback, string terminal)
    {
        var value = string.IsNullOrWhiteSpace(key) ? fallback : PluginManager.GetLocalizationItem(key, fallback);
        return string.IsNullOrWhiteSpace(value) ? terminal : value;
    }
}
