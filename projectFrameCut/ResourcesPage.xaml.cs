using projectFrameCut.Editing;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Services;
using projectFrameCut.Template;
using projectFrameCut.ViewModels;
using System.Diagnostics;
using System.Text;
using Path = System.IO.Path;

namespace projectFrameCut;

public partial class ResourcesPage : ContentPage
{
    private ProjectResourceBrowserViewModel? _viewModel;
    private ProjectResourceClient? _client;
    private bool _loading;

    public ResourcesPage()
    {
        InitializeComponent();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_viewModel is not null) return;
        _loading = true;
        try
        {
            var draft = Shell.Current?.Navigation?.NavigationStack?.OfType<DraftPage>().LastOrDefault();
            EditingClient? editing = draft?.EditingClient;
            if (editing is not null) await ProjectResourceMigration.EnsureAsync(draft!);
            if (editing is null)
            {
                try { editing = EditingRpcBootstrap.Client; }
                catch (InvalidOperationException) { }
            }
            editing ??= LocalProjectResources.Editing;
            if (draft is null) await ProjectResourceMigration.EnsureAsync(editing);
            _client = new(editing);
            _viewModel = new(_client);
            BindingContext = _viewModel;
            await _viewModel.InitializeAsync();
            LibraryPicker.SelectedIndex = Math.Max(0, _viewModel.Libraries.IndexOf(_viewModel.SelectedLibrary!));
            await _viewModel.ReloadAsync();
        }
        catch (Exception ex)
        {
            Shared.Logger.Log(ex, "Initialize project resource page");
            await DisplayAlertAsync("ProjectResource", ex.Message, "好");
        }
        finally { _loading = false; }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_loading || _client is null || _viewModel is null) return;
        _loading = true;
        try { await action(); }
        catch (Exception ex)
        {
            Shared.Logger.Log(ex, "Project resource operation");
            if (_viewModel is not null) _viewModel.Status = ex.Message;
            await DisplayAlertAsync("ProjectResource", ex.Message, "好");
        }
        finally { _loading = false; }
    }

    private async void OnLibraryChanged(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is null || LibraryPicker.SelectedIndex < 0) return;
        await _viewModel.SelectLibraryAsync(_viewModel.Libraries[LibraryPicker.SelectedIndex]);
    });

    private async void OnRefreshClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is null || _client is null) return;
        await _viewModel.InitializeAsync();
        LibraryPicker.SelectedIndex = Math.Max(0, _viewModel.Libraries.IndexOf(_viewModel.SelectedLibrary!));
        await _viewModel.ReloadAsync();
    });

    private async void OnScanClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is null) return;
        var result = await _viewModel.ScanAsync();
        await _viewModel.ReloadAsync();
        if (result.Errors.Count > 0)
            await DisplayAlertAsync("扫描资源库", string.Join(Environment.NewLine, result.Errors.Take(10)), "好");
    });

    private async void OnAddDirectoryClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is null) return;
        var mode = await DisplayActionSheetAsync("添加资源目录", "取消", null, "复制进库", "仅登记外部目录");
        if (mode is not ("复制进库" or "仅登记外部目录")) return;
        var path = await FileSystemService.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(path)) return;
        var result = await _viewModel.RegisterDirectoryAsync(path, mode == "复制进库" ? "copy" : "link");
        await _viewModel.ReloadAsync();
        if (result.Errors.Count > 0)
            await DisplayAlertAsync("添加资源目录", string.Join(Environment.NewLine, result.Errors.Take(10)), "好");
    });

    private async void OnFolderSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is null || _loading) return;
        if (e.CurrentSelection.FirstOrDefault() is not ProjectResourceFolderViewModel folder) return;
        if (sender is CollectionView list) list.SelectedItem = null;
        await RunAsync(async () => await _viewModel.EnterFolderAsync(folder));
    }

    private async void OnBackClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is not null) await _viewModel.GoRootAsync();
    });

    private async void OnRootClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is not null) await _viewModel.GoRootAsync();
    });

    private void OnTileViewClicked(object? sender, EventArgs e)
    {
        if (_viewModel is not null) _viewModel.IsTileView = true;
    }

    private void OnDetailViewClicked(object? sender, EventArgs e)
    {
        if (_viewModel is not null) _viewModel.IsTileView = false;
    }

    private async void OnSearchPressed(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is not null) await _viewModel.LoadItemsAsync();
    });

    private async void OnFilterChanged(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is null) return;
        _viewModel.SortIndex = SortPicker.SelectedIndex;
        await _viewModel.LoadItemsAsync();
    });

    private async void OnResourceSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is null) return;
        _viewModel.SelectedResource = e.CurrentSelection.FirstOrDefault() as ProjectResourceItemViewModel;
        if (_viewModel.SelectedResource is not { } item) return;
        await _viewModel.LoadPreviewAsync(item);
    }

    private async void OnResourceDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_viewModel is null || _client is null || _loading) return;
        if ((sender as BindableObject)?.BindingContext is not ProjectResourceItemViewModel item) return;
        if (!item.CanOpen) return;
        await RunAsync(async () =>
        {
            _viewModel.SelectedResource = item;
            await _viewModel.LoadPreviewAsync(item);
            await OpenResourceAsync(item);
        });
    }

    private async void OnOpenResourceClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item || !item.CanOpen) return;
        await OpenResourceAsync(item);
    });

    private Task OpenResourceAsync(ProjectResourceItemViewModel item) => item.Kind switch
    {
        ProjectResourceKinds.Template => OpenTemplateResourceAsync(item),
        ProjectResourceKinds.TextStyle => ShowTextStylePreviewAsync(item),
        ProjectResourceKinds.VectorComposition => ShowVectorCompositionPreviewAsync(item),
        ProjectResourceKinds.EffectGroup => ShowEffectGroupGraphAsync(item),
        ProjectResourceKinds.AssemblySource => ShowResourceDetailsAsync(item),
        _ => OpenCustomPluginResourceAsync(item)
    };

    private async Task OpenCustomPluginResourceAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel?.SelectedLibrary is not { } library) return;
        if (!ProjectResourceKindRegistry.Shared.TryGetEntry(item.Kind, out var pluginId, out var descriptor)
            || descriptor?.OpenHandler is null)
            return;

        var package = await DownloadResourceAsync(item);
        var extractDir = Path.Combine(MauiProgram.CachePath, "resource-open", $"{item.Id:N}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(extractDir);
        var fullExtractRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(extractDir)) + Path.DirectorySeparatorChar;
        foreach (var (relativePath, content) in package.Files)
        {
            var destination = Path.GetFullPath(Path.Combine(extractDir, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(fullExtractRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"资源包包含非法路径：{relativePath}");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllBytesAsync(destination, content);
        }

        var action = descriptor.OpenHandler(new ProjectResourceOpenContext(library.Scope, item.Record, extractDir));
        if (action is null) return;

        var packageRoot = PluginService.TryGetPluginPackageRoot(pluginId);
        if (string.IsNullOrWhiteSpace(packageRoot) || !Directory.Exists(packageRoot))
            throw new InvalidOperationException("找不到插件包目录，无法启动插件程序。");

        var fullPackageRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packageRoot)) + Path.DirectorySeparatorChar;
        if (string.IsNullOrWhiteSpace(action.ExecutableRelativePath) || Path.IsPathRooted(action.ExecutableRelativePath))
            throw new InvalidOperationException("插件返回的目标可执行文件路径无效（必须为插件包内的相对路径）。");

        var fullExe = Path.GetFullPath(Path.Combine(packageRoot, action.ExecutableRelativePath));
        if (!fullExe.StartsWith(fullPackageRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("插件返回的目标可执行文件超出了插件包目录。");
        if (!File.Exists(fullExe))
            throw new FileNotFoundException($"找不到插件目标可执行文件：{action.ExecutableRelativePath}");

        var workingDir = Path.GetDirectoryName(fullExe) ?? packageRoot;
        if (!string.IsNullOrWhiteSpace(action.WorkingDirectoryRelativePath))
        {
            if (Path.IsPathRooted(action.WorkingDirectoryRelativePath))
                throw new InvalidOperationException("插件返回的工作目录路径无效（必须为插件包内的相对路径）。");
            var candidateDir = Path.GetFullPath(Path.Combine(packageRoot, action.WorkingDirectoryRelativePath));
            if (!candidateDir.StartsWith(fullPackageRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("插件返回的工作目录超出了插件包目录。");
            if (Directory.Exists(candidateDir)) workingDir = candidateDir;
        }

        var pluginName = PluginManager.LoadedPlugins.TryGetValue(pluginId, out var plugin) && !string.IsNullOrWhiteSpace(plugin.Name)
            ? plugin.Name
            : pluginId;
        var args = action.Arguments ?? [];
        var argsDisplay = args.Count == 0 ? "（无）" : string.Join(" ", args);
        var messageLines = new List<string>
        {
            $"插件「{pluginName}」请求启动其包内程序以打开资源「{item.Name}」：",
            "",
            $"程序：{action.ExecutableRelativePath}",
            $"参数：{argsDisplay}"
        };
        if (!string.IsNullOrWhiteSpace(action.Description))
            messageLines.Add($"说明：{action.Description}");

        var confirmed = await DisplayAlertAsync("确认启动插件程序", string.Join(Environment.NewLine, messageLines), "允许启动", "取消");
        if (!confirmed) return;

        var startInfo = new ProcessStartInfo
        {
            FileName = fullExe,
            WorkingDirectory = workingDir,
            UseShellExecute = false
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);
        Process.Start(startInfo);
    }

    private async Task<ProjectResourcePackageContent> DownloadResourceAsync(ProjectResourceItemViewModel item)
    {
        if (_client is null || _viewModel?.SelectedLibrary is not { } library)
            throw new InvalidOperationException("没有可用的资源库。");
        var bytes = await _client.DownloadPackageAsync(library.Scope, item.Id, item.Record.ContentHash);
        return ProjectResourceClient.ReadPackage(bytes);
    }

    private async Task OpenTemplateResourceAsync(ProjectResourceItemViewModel item)
    {
        var package = await DownloadResourceAsync(item);
        if (!package.Files.TryGetValue(ProjectResourceKinds.TemplatePayload, out var templatePackage))
            throw new InvalidDataException("模板资源缺少模板包。");
        var (template, extractDir) = await TemplatePackageIO.ExtractTemplatePackageAsync(templatePackage, DraftPage.DraftJSONOption);
        try
        {
            var view = new TemplateCreatePage(template);
            view.ConfigureForProjectCreationMode();
            var page = new ContentPage { Title = $"模板 · {item.Name}", Content = view };
            view.CloseRequested += async () =>
            {
                await Navigation.PopAsync();
                TemplatePackageIO.TryCleanupExtractDir(extractDir);
            };
            page.NavigatedFrom += (_, _) =>
            {
                if (!Navigation.NavigationStack.Contains(page)) TemplatePackageIO.TryCleanupExtractDir(extractDir);
            };
            await Navigation.PushAsync(page);
        }
        catch
        {
            TemplatePackageIO.TryCleanupExtractDir(extractDir);
            throw;
        }
    }

    private async Task ShowTextStylePreviewAsync(ProjectResourceItemViewModel item)
    {
        var package = await DownloadResourceAsync(item);
        if (!package.Files.TryGetValue(ProjectResourceKinds.TextStylePayload, out var style))
            throw new InvalidDataException("文本样式资源缺少样式内容。");
        var preset = TextStyleStore.Parse(style);
        await Navigation.PushAsync(new TextStylePreviewPage(
            preset, item.Name, item.Record.Description,
            $"大小 {item.SizeDisplay} · 修改 {item.ModifiedDisplay}"));
    }

    private async Task ShowVectorCompositionPreviewAsync(ProjectResourceItemViewModel item)
    {
        var package = await DownloadResourceAsync(item);
        if (!package.Files.TryGetValue(ProjectResourceKinds.VectorCompositionPayload, out var content))
            throw new InvalidDataException("矢量组合资源缺少内容。");
        await Navigation.PushAsync(new VectorCompositionPreviewPage(
            Encoding.UTF8.GetString(content), item.Name, item.Record.Description,
            $"大小 {item.SizeDisplay} · 修改 {item.ModifiedDisplay}"));
    }

    private async Task ShowEffectGroupGraphAsync(ProjectResourceItemViewModel item)
    {
        var package = await DownloadResourceAsync(item);
        if (!package.Files.TryGetValue(ProjectResourceKinds.EffectGroupPayload, out var content))
            throw new InvalidDataException("Effect 组资源缺少内容。");
        var template = await Task.Run(() => EffectGroupStore.Parse(content));
        var providers = template.Providers.ToDictionary(provider => provider.Id);
        string ProviderName(Guid id) => providers.TryGetValue(id, out var provider)
            ? string.IsNullOrWhiteSpace(provider.Name) ? provider.TypeName : provider.Name
            : id.ToString()[..8];
        string SourceName(string source)
        {
            if (ValueProviderFrameContext.IsBuiltInSource(source)) return source;
            if (EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var id, out var output) && providers.ContainsKey(id))
                return output is null ? ProviderName(id) : $"{ProviderName(id)} → {output}";
            return source;
        }

        var stack = new VerticalStackLayout { Padding = 16, Spacing = 6 };
        stack.Children.Add(new Label { Text = item.Name, FontAttributes = FontAttributes.Bold, FontSize = 20 });
        stack.Children.Add(new Label
        {
            Text = $"节点 {template.Providers.Length} · 分组 {template.Groups.Count} · {item.SizeDisplay}",
            FontSize = 12, Opacity = 0.7
        });
        foreach (var group in template.Groups)
        {
            stack.Children.Add(new Label
            {
                Text = group.Name, FontAttributes = FontAttributes.Bold, FontSize = 15,
                Margin = new Thickness(0, 12, 0, 0)
            });
            foreach (var providerId in group.ProviderIds)
            {
                if (!providers.TryGetValue(providerId, out var provider)) continue;
                stack.Children.Add(new Label
                {
                    Text = string.IsNullOrWhiteSpace(provider.TypeName)
                        ? ProviderName(providerId) : $"{ProviderName(providerId)} · {provider.TypeName}",
                    FontSize = 13
                });
                foreach (var (field, source) in provider.AnchorsBindingState
                             .Where(pair => pair.Value != IEffectProvider.NoConnectionGUID.ToString())
                             .OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    stack.Children.Add(new Label
                    {
                        Text = $"{field} ← {SourceName(source)}",
                        FontSize = 12, Opacity = 0.8, Margin = new Thickness(16, 0, 0, 0)
                    });
                }
            }
        }
        if (template.Providers.All(provider => provider.AnchorsBindingState.Values
                .All(source => source == IEffectProvider.NoConnectionGUID.ToString())))
            stack.Children.Add(new Label { Text = "这个 Effect 组没有内部连接。", FontSize = 12, Opacity = 0.7 });
        await Navigation.PushAsync(new ContentPage
        {
            Title = $"Effect 组 · {item.Name}",
            Content = new ScrollView { Content = stack }
        });
    }

    private async Task ShowResourceDetailsAsync(ProjectResourceItemViewModel item)
    {
        var lines = new List<string>
        {
            $"类型：{item.KindName}",
            $"大小：{item.SizeDisplay}",
            $"修改：{item.ModifiedDisplay}",
        };
        if (!string.IsNullOrWhiteSpace(item.Record.Description)) lines.Add($"说明：{item.Record.Description}");
        if (!string.IsNullOrWhiteSpace(item.Record.Origin)) lines.Add($"来源：{item.Record.Origin}");
        lines.Add($"内容哈希：{item.Record.ContentHash}");
        lines.Add("这个资源不提供直接操作，仅供查看信息。");
        await DisplayAlertAsync(item.Name, string.Join(Environment.NewLine, lines), "好");
    }

    private async void OnRenameResourceClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item || _viewModel.SelectedLibrary is not { } library) return;
        var name = await DisplayPromptAsync("重命名资源", "名称", accept: "保存", cancel: "取消", initialValue: item.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        await _client!.MutateAsync(library.Scope, new()
        {
            Action = "renameResource", Id = item.Id, Name = name, Description = item.Record.Description,
            ExpectedRevision = library.Info.Revision
        });
        await _viewModel.ReloadAsync();
    });

    private async void OnDuplicateClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item || _viewModel.SelectedLibrary is not { } library) return;
        await _client!.MutateAsync(library.Scope, new()
        {
            Action = "duplicateResource", Id = item.Id, Name = item.Name + " 副本",
            ExpectedRevision = library.Info.Revision
        });
        await _viewModel.ReloadAsync();
    });

    private async void OnDeleteResourceClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item || _viewModel.SelectedLibrary is not { } library) return;
        if (!await DisplayAlertAsync("删除资源", $"从库中删除「{item.Name}」？已经添加到项目中的内容不会改变。", "删除", "取消")) return;
        await _client!.MutateAsync(library.Scope, new()
        {
            Action = "deleteResource", Id = item.Id, ExpectedRevision = library.Info.Revision
        });
        await _viewModel.ReloadAsync();
    });

    private sealed record PickedPackage(byte[] Bytes, ProjectResourcePackageContent Content);

    /// <summary>裸 .json 文件可能对应的资源类型，导入时由用户选择。</summary>
    private static readonly (string Kind, string Label, string PayloadPath, string Description)[] JsonImportKinds =
    [
        (ProjectResourceKinds.TextStyle, "文本样式", ProjectResourceKinds.TextStylePayload, "导入的文本样式"),
        (ProjectResourceKinds.VectorComposition, "矢量组合", ProjectResourceKinds.VectorCompositionPayload, "导入的矢量组合")
    ];

    private async Task<string?> AskJsonKindAsync()
    {
        var choice = await DisplayActionSheetAsync("这个 .json 文件是什么类型的资源？", "取消", null,
            JsonImportKinds.Select(item => item.Label).ToArray());
        foreach (var kind in JsonImportKinds)
            if (kind.Label == choice) return kind.Kind;
        return null;
    }

    private async Task<PickedPackage?> PickPackageAsync(string? expectedKind)
    {
        var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "选择 ProjectResource 包或资源文件" });
        if (file is null) return null;
        var bytes = await File.ReadAllBytesAsync(file.FullPath);
        var extension = Path.GetExtension(file.FullPath).ToLowerInvariant();
        if (extension == ".pjfcr") return new(bytes, ProjectResourceClient.ReadPackage(bytes));
        if (extension == ".json")
        {
            // 更新已有资源时类型已经确定，只有导入才需要询问用户
            var kind = JsonImportKinds.Any(item => item.Kind == expectedKind)
                ? expectedKind!
                : await AskJsonKindAsync();
            if (kind is null) return null;
            var target = JsonImportKinds.First(item => item.Kind == kind);
            var package = ProjectResourceClient.BuildPackage(target.Kind, 1,
                Path.GetFileNameWithoutExtension(file.FullPath), target.Description,
                new Dictionary<string, byte[]> { [target.PayloadPath] = bytes });
            return new(package, ProjectResourceClient.ReadPackage(package));
        }
        if (extension == ".pjfcebg")
        {
            var package = ProjectResourceClient.BuildPackage(ProjectResourceKinds.EffectGroup, 1,
                Path.GetFileNameWithoutExtension(file.FullPath), "导入的 Effect 组",
                new Dictionary<string, byte[]> { [ProjectResourceKinds.EffectGroupPayload] = bytes });
            return new(package, ProjectResourceClient.ReadPackage(package));
        }
        var customMatches = ProjectResourceKindRegistry.Shared.GetAll()
            .Where(descriptor => descriptor.ImportExtensions is not null
                && descriptor.ImportExtensions.Any(ext =>
                    string.Equals(ext.StartsWith('.') ? ext : "." + ext, extension, StringComparison.OrdinalIgnoreCase)))
            .Where(descriptor => expectedKind is null || string.Equals(descriptor.Kind, expectedKind, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (customMatches.Count > 0)
        {
            ProjectResourceKindDescriptor? target = customMatches.Count == 1 ? customMatches[0] : null;
            if (target is null)
            {
                var labels = customMatches.Select(d => ProjectResourceKindDisplay.DisplayName(d.Kind)).ToArray();
                var chosen = await DisplayActionSheetAsync("选择要导入的自定义资源类型", "取消", null, labels);
                var chosenIndex = Array.IndexOf(labels, chosen);
                if (chosenIndex >= 0) target = customMatches[chosenIndex];
            }
            if (target is null) return null;
            var payloadPath = string.IsNullOrWhiteSpace(target.CanonicalPayloadPath)
                ? Path.GetFileName(file.FullPath)
                : target.CanonicalPayloadPath;
            var package = ProjectResourcePackageIO.BuildPackage(target.Kind, target.PayloadSchema,
                Path.GetFileNameWithoutExtension(file.FullPath), target.Description,
                new Dictionary<string, byte[]> { [payloadPath] = bytes });
            return new(package, ProjectResourcePackageIO.ReadPackage(package));
        }
        throw new InvalidDataException("请选择 .pjfcr 资源包、.json 资源文件、Effect 组 .pjfcEBG 文件或已注册插件支持的文件。");
    }

    private async Task RefreshCurrentAsync()
    {
        if (_viewModel is null) return;
        await _viewModel.InitializeAsync();
        LibraryPicker.SelectedIndex = Math.Max(0, _viewModel.Libraries.IndexOf(_viewModel.SelectedLibrary!));
        await _viewModel.ReloadAsync();
    }

    private async void OnImportClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedLibrary is not { } library) return;
        var picked = await PickPackageAsync(null);
        if (picked is null) return;
        var manifest = picked.Content.Manifest;
        await _client!.UploadAsync(new()
        {
            Scope = library.Scope, Kind = manifest.Kind,
            Name = string.IsNullOrWhiteSpace(manifest.Name) ? "导入的资源" : manifest.Name,
            Description = manifest.Description,
            ExpectedRevision = library.Info.Revision, Origin = "import"
        }, picked.Bytes);
        await _viewModel.ReloadAsync();
    });

    private async void OnUpdateContentClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item || _viewModel.SelectedLibrary is not { } library) return;
        var picked = await PickPackageAsync(item.Kind);
        if (picked is null) return;
        if (!string.Equals(picked.Content.Manifest.Kind, item.Kind, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新内容时不能改变资源类型。");
        await _client!.UploadAsync(new()
        {
            Scope = library.Scope, Kind = item.Kind, Name = item.Name, Description = item.Record.Description,
            ReplaceId = item.Id, ExpectedRevision = library.Info.Revision, Origin = item.Record.Origin
        }, picked.Bytes);
        await _viewModel.ReloadAsync();
    });

    private async void OnExportClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item || _viewModel.SelectedLibrary is not { } library) return;
        var bytes = await _client!.DownloadPackageAsync(library.Scope, item.Id, item.Record.ContentHash);
        await FileSystemService.SaveAFile(item.Name + ".pjfcr", new MemoryStream(bytes));
    });

    private async void OnTransferClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item || _viewModel.SelectedLibrary is not { } source) return;
        var targets = _viewModel.Libraries.Where(library => library.Scope != source.Scope && library.Info.CanWrite).ToArray();
        if (targets.Length == 0) throw new InvalidOperationException("没有其他可写的资源库。");
        var action = await DisplayActionSheetAsync("复制或移动", "取消", null, "复制到其他库…", "移动到其他库…");
        if (action is not ("复制到其他库…" or "移动到其他库…")) return;
        ProjectResourceLibraryViewModel? target = targets.Length == 1 ? targets[0] : null;
        if (target is null)
        {
            var targetName = await DisplayActionSheetAsync("目标库", "取消", null, targets.Select(item => item.DisplayName).ToArray());
            target = targets.FirstOrDefault(library => library.DisplayName == targetName);
        }
        if (target is null) return;
        var bytes = await _client!.DownloadPackageAsync(source.Scope, item.Id, item.Record.ContentHash);
        var targetRevision = (await _client.ListLibrariesAsync()).First(library => library.Scope == target.Scope).Revision;
        await _client.UploadAsync(new()
        {
            Scope = target.Scope, Kind = item.Kind, Name = item.Name, Description = item.Record.Description,
            ExpectedRevision = targetRevision, Origin = $"copy:{source.Scope}"
        }, bytes);
        if (action.StartsWith("移动", StringComparison.Ordinal))
        {
            await _client.MutateAsync(source.Scope, new()
            {
                Action = "deleteResource", Id = item.Id, ExpectedRevision = source.Info.Revision
            });
        }
        await RefreshCurrentAsync();
    });
}
