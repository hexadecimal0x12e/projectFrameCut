using System.Collections.ObjectModel;
using System.Text;
using projectFrameCut.DraftStuff;
using projectFrameCut.Editing;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Services;
using projectFrameCut.Template;

namespace projectFrameCut.ViewModels;

public sealed class CatalogResourceItemViewModel
{
    public ProjectResourceRecord Record { get; }
    public string Scope { get; }
    public string ScopeName => Scope == "project" ? "当前项目" : "全局";
    public string Name => Record.Name;
    public string Description => string.IsNullOrWhiteSpace(Record.Description) ? KindName : Record.Description;
    public string KindName => ProjectResourceKindDisplay.DisplayName(Record.Kind);
    public string Icon => ProjectResourceKindDisplay.Icon(Record.Kind);
    public string ScopeBadge => $"{ScopeName} · {KindName}";
    public bool CanAdd { get; }
    public string UnavailableReason { get; }
    public Command AddCommand { get; }
    public Command MenuCommand { get; }

    public CatalogResourceItemViewModel(ProjectAddClipViewModel parent, ProjectResourceClient client, string scope, ProjectResourceRecord record)
    {
        Record = record;
        Scope = scope;
        bool supported = record.Kind is ProjectResourceKinds.Template or ProjectResourceKinds.TextStyle;
        if (parent.IsReadonly)
        {
            CanAdd = false;
            UnavailableReason = "当前项目为只读";
        }
        else if (!supported)
        {
            CanAdd = false;
            UnavailableReason = record.Kind switch
            {
                ProjectResourceKinds.EffectGroup => "请在效果绑定面板中选择目标片段后应用",
                ProjectResourceKinds.VectorComposition => "请从图形编辑入口添加",
                ProjectResourceKinds.AssemblySource => "请在项目设置的“外置源”中添加",
                _ => "当前版本不能直接添加这种资源"
            };
        }
        else
        {
            CanAdd = true;
            UnavailableReason = "";
        }
        AddCommand = new Command(async () => await parent.AddCatalogResourceAsync(this), () => CanAdd);
        MenuCommand = new Command(async () => await parent.ShowCatalogResourceMenuAsync(this));
    }
}

public partial class ProjectAddClipViewModel
{
    public ObservableCollection<CatalogResourceItemViewModel> CatalogResources { get; } = new();
    public ObservableCollection<CatalogResourceItemViewModel> FilteredCatalogResources { get; } = new();
    public int CatalogKindFilter { get; set; }
    public int CatalogScopeFilter { get; set; }
    public string CatalogSearchText { get; set; } = "";
    private int _catalogLoadVersion;

    public async Task InitializeCatalogResourcesAsync()
    {
        int version = ++_catalogLoadVersion;
        try
        {
            await ProjectResourceMigration.EnsureAsync(_draftPage);
            if (_draftPage.EditingClient is not { } editing) return;
            var client = new ProjectResourceClient(editing);
            var result = new List<CatalogResourceItemViewModel>();
            foreach (var library in await client.ListLibrariesAsync())
            {
                var offset = 0;
                while (true)
                {
                    var page = await client.QueryAsync(new() { Scope = library.Scope, Offset = offset, Limit = 200 });
                    result.AddRange(page.Items.Select(item => new CatalogResourceItemViewModel(this, client, library.Scope, item)));
                    if (!page.HasMore) break;
                    offset += page.Items.Count;
                }
            }
            if (version != _catalogLoadVersion) return;
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                CatalogResources.Clear();
                foreach (var item in result.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
                    CatalogResources.Add(item);
                FilterCatalogResources();
            });
        }
        catch (Exception ex)
        {
            Log(ex, "Load project resources", this);
        }
    }

    public void FilterCatalogResources()
    {
        var kind = CatalogKindFilter is > 0 and <= 5 ? ProjectResourceKindDisplay.Names[CatalogKindFilter - 1].Kind : "";
        var scope = CatalogScopeFilter switch { 1 => "project", 2 => "global", _ => "" };
        var search = CatalogSearchText.Trim();
        FilteredCatalogResources.Clear();
        foreach (var item in CatalogResources)
        {
            if (kind.Length > 0 && item.Record.Kind != kind) continue;
            if (scope.Length > 0 && item.Scope != scope) continue;
            if (search.Length > 0 && !item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                && !item.Description.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            FilteredCatalogResources.Add(item);
        }
    }

    public async Task AddCatalogResourceAsync(CatalogResourceItemViewModel item)
    {
        if (!item.CanAdd || _draftPage.EditingClient is not { } editing) return;
        try
        {
            var client = new ProjectResourceClient(editing);
            var bytes = await client.DownloadPackageAsync(item.Scope, item.Record.Id, item.Record.ContentHash);
            var package = ProjectResourceClient.ReadPackage(bytes);
            if (item.Record.Kind == ProjectResourceKinds.TextStyle)
            {
                if (!package.Files.TryGetValue(ProjectResourceKinds.TextStylePayload, out var style))
                    throw new InvalidDataException("文本样式资源缺少样式内容。");
                var preset = TextStyleStore.Parse(style);
                if (!HasTextToAdd) TextToAdd = string.IsNullOrWhiteSpace(preset.SampleText) ? preset.Name : preset.SampleText;
                var provider = new TextStyleProviderItemViewModel(this, preset, true, TextStyleStore.GetError(preset));
                if (!provider.CanAdd) throw new InvalidOperationException(provider.Error ?? "无法在当前项目中使用这个文本样式。");
                await AddTextClipWithStyleProvider(provider);
            }
            else if (item.Record.Kind == ProjectResourceKinds.Template)
            {
                await AddTemplateResourceAsync(item, package);
            }
        }
        catch (Exception ex)
        {
            Log(ex, $"Add project resource {item.Name}", this);
            await _draftPage.DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
    }

    public async Task ShowCatalogResourceMenuAsync(CatalogResourceItemViewModel item)
    {
        var options = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.Record.Description)) options.Add("查看说明");
        if (!item.CanAdd && !string.IsNullOrWhiteSpace(item.UnavailableReason)) options.Add("为什么不能添加");
        if (options.Count == 0) return;
        var selected = await _draftPage.DisplayActionSheetAsync(item.Name, Localized._Cancel, null, options.ToArray());
        if (selected == "查看说明")
            await _draftPage.DisplayAlertAsync(item.Name, item.Record.Description, Localized._OK);
        else if (selected == "为什么不能添加")
            await _draftPage.DisplayAlertAsync(item.Name, item.UnavailableReason, Localized._OK);
    }

    internal Task AddTemplatePackageAsync(string name, ProjectResourcePackageContent package)
        => AddTemplateResourceAsync(name, package);

    private Task AddTemplateResourceAsync(CatalogResourceItemViewModel item, ProjectResourcePackageContent package)
        => AddTemplateResourceAsync(item.Name, package);

    private async Task AddTemplateResourceAsync(string name, ProjectResourcePackageContent package)
    {
        if (!package.Files.TryGetValue(ProjectResourceKinds.TemplatePayload, out var packageBytes)
            || !package.Files.TryGetValue(ProjectResourceKinds.TemplateListing, out var listingBytes))
            throw new InvalidDataException("模板资源缺少模板包或列表信息。");
        var listing = TemplatePackageIO.LoadListingTemplate(Encoding.UTF8.GetString(listingBytes));
        if (ScriptTemplateRunner.IsRunning(_draftPage)) return;
        string? temp = null;
        ScriptTemplateRunner? runner = null;
        try
        {
            _draftPage.CancelPendingClipPlacement();
            var (template, extracted) = await TemplatePackageIO.ExtractTemplatePackageAsync(packageBytes, DraftPage.DraftJSONOption);
            temp = extracted;
            if (template is ScriptBasedTemplateStructure && (_draftPage.IsReadonly || _draftPage.IsRemoteProject || _draftPage.IsClosed))
                throw new InvalidOperationException("Script templates require an open, writable local project.");
            var values = await PromptTemplateValuesWithViewAsync(template, name);
            if (values is null) return;
            if (template is ScriptBasedTemplateStructure script)
            {
                runner = await ScriptTemplateRunner.PrepareWithUiAsync(_draftPage, script, values);
                if (runner is null) return;
                template = new JSONBasedTemplateStructure
                {
                    Project = script.Project, Draft = script.Draft, Variables = script.Variables,
                    VariableDefinitions = script.VariableDefinitions, AssetHashTable = script.AssetHashTable,
                    HaveAsset = script.HaveAsset
                };
            }
            if (_draftPage.IsClosed) return;
            if (template is JSONBasedTemplateStructure json)
                await AddTemplateCoreAsync(new TemplateItemViewModel(this) { Name = name, Template = template, TemplateId = listing.TemplateID },
                    json, values, runner);
        }
        finally
        {
            TemplatePackageIO.TryCleanupExtractDir(temp);
            if (runner is not null && !ReferenceEquals(_draftPage.PendingScriptTemplate, runner)) await runner.DisposeAsync();
        }
    }

    internal bool IsReadonly => _draftPage.IsReadonly;

    internal static List<(string Type, string PluginId, string PluginName, bool Audio)> FindResourceBoundVirtualSources(string resourceKind)
    {
        var matches = new List<(string Type, string PluginId, string PluginName, bool Audio)>();
        if (string.IsNullOrWhiteSpace(resourceKind)) return matches;

        foreach (var plugin in PluginManager.LoadedPlugins.Values.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            string[] videoTypes = [];
            string[] audioTypes = [];
            try { videoTypes = plugin.VirtualVideoSourceProvider.Keys.ToArray(); }
            catch (Exception ex) { Log(ex, $"List virtual video sources of plugin {plugin.PluginID}"); }
            foreach (var type in videoTypes)
            {
                try
                {
                    using var instance = plugin.VirtualVideoSourceCreator(type);
                    if (instance is IResourceBoundVirtualSource rb
                        && string.Equals(rb.ResourceKind, resourceKind, StringComparison.OrdinalIgnoreCase))
                        matches.Add((type, plugin.PluginID, plugin.Name, false));
                }
                catch (Exception ex) { Log(ex, $"Inspect virtual video source '{type}' of plugin {plugin.PluginID}"); }
            }

            try { audioTypes = plugin.VirtualAudioSourceProvider.Keys.ToArray(); }
            catch (Exception ex) { Log(ex, $"List virtual audio sources of plugin {plugin.PluginID}"); }
            foreach (var type in audioTypes)
            {
                try
                {
                    using var instance = plugin.VirtualAudioSourceCreator(type);
                    if (instance is IResourceBoundVirtualSource rb
                        && string.Equals(rb.ResourceKind, resourceKind, StringComparison.OrdinalIgnoreCase))
                        matches.Add((type, plugin.PluginID, plugin.Name, true));
                }
                catch (Exception ex) { Log(ex, $"Inspect virtual audio source '{type}' of plugin {plugin.PluginID}"); }
            }
        }
        return matches;
    }

    internal async Task<bool> TryPlaceResourceBoundVirtualSourceAsync(string resourceScope, ProjectResourceRecord record)
    {
        var matches = FindResourceBoundVirtualSources(record.Kind);
        if (matches.Count == 0) return false;
        if (_draftPage.IsReadonly) return true;

        var editing = _draftPage.EditingClient;
        if (editing is null)
        {
            try { editing = EditingRpcBootstrap.Client; }
            catch (InvalidOperationException) { }
        }
        editing ??= LocalProjectResources.Editing;
        if (!ProjectResourceSourceRuntime.IsAvailable)
            ProjectResourceSourceRuntime.Attach(editing);

        (string Type, string PluginId, string PluginName, bool Audio) chosen = matches[0];
        if (matches.Count > 1)
        {
            var labels = matches.Select(m => $"{(string.IsNullOrWhiteSpace(m.PluginName) ? m.PluginId : m.PluginName)} · {m.Type}").ToArray();
            var selected = await _draftPage.DisplayActionSheetAsync(record.Name, Localized._Cancel, null, labels);
            var index = Array.IndexOf(labels, selected);
            if (index < 0) return true;
            chosen = matches[index];
        }

        var vm = new NonFileSourceItemViewModel(this, chosen.Type, chosen.PluginId, chosen.PluginName, chosen.Audio, resourceScope, record);
        AddVirtualSourceClip(vm);
        return true;
    }
}
