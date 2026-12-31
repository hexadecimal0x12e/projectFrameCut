using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;
using LocalizedResources;
using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.ApplicationAPIBase.Project;
using Path = System.IO.Path;
using Switch = Microsoft.Maui.Controls.Switch;
using projectFrameCut.ApplicationAPIBase.Effect;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.Asset;
using projectFrameCut.Controls;
using projectFrameCut.Render;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace projectFrameCut.DraftStuff;

public partial class DraftSettingPage
{
    #region mgnt
    private View BuildCompatibilityTab()
    {
        PropertyPanelBuilder ppb = new();
        ppb.AddButton(Localized.DraftSettingPage_Tab_Compatibility_UpgradePlaceResize, UpgradePlaceResizeButton_Clicked);
        return ppb.BuildWithScrollView();
    }

    public View BuildClipAndAssetManageTab()
    {
        if (!TryLoadJsonProjectData(out var project, out var draft, out var assets, out var projectRoot, out var error))
        {
            var errorLayout = new VerticalStackLayout
            {
                Spacing = 10,
                Padding = new Thickness(10),
                Children =
                {
                    new Label
                    {
                        Text = error,
                        TextColor = Colors.IndianRed,
                        LineBreakMode = LineBreakMode.CharacterWrap
                    }
                }
            };

            return new ScrollView { Content = errorLayout };
        }

        var missingFiles = ReadAssetFilesAsync(CancellationToken.None).ConfigureAwait(false).GetAwaiter().GetResult().Where(f => f.IsMissing).ToArray();
        var clips = GetEditableClipDtos(draft)
            .Where(c => IsRealClipId(c.Id) && !RenderOutputClip.IsRenderOutput(c))
            .OrderByDescending(c => missingFiles.Any(f => f.Matches(c.FilePath
                ?? c.MetaData?.GetValueOrDefault("FilePath")?.ToString(), projectRoot)))
            .ThenBy(c => c.LayerIndex)
            .ThenBy(c => c.StartFrame)
            .ToList();

        var root = new VerticalStackLayout
        {
            Spacing = 10,
            Padding = new Thickness(10)
        };

        root.Children.Add(new Label
        {
            Text = Localized.DraftSettingPage_Tab_ClipMgnt_Warn,
            FontSize = 18,
            LineBreakMode = LineBreakMode.CharacterWrap,
            TextColor = Colors.Yellow,
            Background = Colors.Black
        });

        root.Children.Add(new Label
        {
            Text = Localized.DraftSettingPage_Tab_ClipMgnt_ProjInfo(project?.ProjectName ?? "?", clips.Count),
            FontSize = 12,
            LineBreakMode = LineBreakMode.CharacterWrap
        });

        if (clips.Count == 0)
        {
            root.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_ClipMgnt_NoData,
                Opacity = 0.75
            });
        }

        foreach (var clip in clips)
        {
            root.Children.Add(BuildStandaloneClipEditorCard(clip, draft, clips, assets, projectRoot));
        }

        root.Children.Add(new BoxView
        {
            HeightRequest = 1,
            Color = Colors.Gray,
            Opacity = 0.35,
            Margin = new Thickness(0, 6)
        });

        root.Children.Add(new Label
        {
            Text = Localized.DraftSettingPage_Tab_ClipMgnt_ProjAssetInfo(assets.Count),
            FontSize = 18,
            FontAttributes = FontAttributes.Bold
        });

        if (assets.Count == 0)
        {
            root.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_ClipMgnt_NoData,
                Opacity = 0.75
            });
        }

        foreach (var asset in assets.OrderByDescending(a => missingFiles.Any(f => f.AssetIds.Contains(a.AssetId ?? string.Empty)
            || f.Matches(a.Path, projectRoot))).ThenBy(a => a.Name))
        {
            root.Children.Add(BuildStandaloneAssetEditorCard(asset, draft, clips, assets, projectRoot));
        }

        return new ScrollView { Content = root };
    }

    private View BuildStandaloneClipEditorCard(ClipDraftDTO clip, DraftStructureJSON draft, List<ClipDraftDTO> clips, List<AssetItem> assets, string projectRoot)
    {

        var frame = new Border
        {
            Padding = new Thickness(10),
            Margin = new Thickness(0, 4),
            Stroke = Colors.Gray,
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Background = new SolidColorBrush(Colors.Transparent)
        };

        var nameEntry = new Entry { Text = clip.Name, Placeholder = "Name", HorizontalOptions = LayoutOptions.Fill };
        var trackEntry = new Entry { Text = clip.LayerIndex.ToString(), Placeholder = "Track", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var startFrameEntry = new Entry { Text = clip.StartFrame.ToString(), Placeholder = "Start frame", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var lengthEntry = new Entry { Text = clip.Duration.ToString(), Placeholder = "Length", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var relStartEntry = new Entry { Text = clip.RelativeStartFrame.ToString(), Placeholder = "Relative start(frame)", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var targetXEntry = new Entry { Text = clip.TargetX.ToString(), Placeholder = "TargetX", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var targetYEntry = new Entry { Text = clip.TargetY.ToString(), Placeholder = "TargetY", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var targetWEntry = new Entry { Text = clip.TargetWidth.ToString(), Placeholder = "TargetWidth", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var targetHEntry = new Entry { Text = clip.TargetHeight.ToString(), Placeholder = "TargetHeight", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };

        var infoLabel = new Label
        {
            Text = $"{clip.Name} | {clip.Id} | {Localized.DraftPage_Track((int)clip.LayerIndex)}",
            FontAttributes = FontAttributes.Bold,
            FontSize = 13
        };

        var sourceLabel = new Label
        {
            Text = clip.FilePath,
            FontSize = 11,
            Opacity = 0.75,
            LineBreakMode = LineBreakMode.CharacterWrap
        };

        var saveButton = new Button
        {
            Text = Localized._Save,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Center
        };

        var deleteButton = new Button
        {
            Text = Localized.HomePage_ProjectContextMenu_Delete,
            BackgroundColor = Colors.IndianRed,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Center
        };


        var layout = new VerticalStackLayout { Spacing = 6 };
        layout.Children.Add(infoLabel);
        layout.Children.Add(sourceLabel);
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "Name", VerticalOptions = LayoutOptions.Center }, nameEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "Track", VerticalOptions = LayoutOptions.Center }, trackEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "StartFrame", VerticalOptions = LayoutOptions.Center }, startFrameEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "Duration", VerticalOptions = LayoutOptions.Center }, lengthEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "RelativeStartPoint", VerticalOptions = LayoutOptions.Center }, relStartEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "TargetX", VerticalOptions = LayoutOptions.Center }, targetXEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "TargetY", VerticalOptions = LayoutOptions.Center }, targetYEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "TargetWidth", VerticalOptions = LayoutOptions.Center }, targetWEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "TargetHeight" }, targetHEntry }, Spacing = 8 });

        // Effect management now runs on the IEffectProvider system.
        // EffectProviders is the preferred shape; legacy EffectBundles is still auto-migrated
        // when no provider data exists (keep-for-compatibility read). If plugins are not loaded
        // or migration fails, the effect section shows a fallback message instead of crashing.
        var effectProviders = new List<(IEffectProvider Provider, bool MigratedFromBundle)>();
        string? providerLoadError = null;
        try
        {
            if (clip.EffectProviders is { Length: > 0 } || clip.EffectBundles is { Length: > 0 })
            {
                var factories = EffectServices.GetAvailableEffectProviders();
                if (factories.Count == 0)
                {
                    providerLoadError = "Effect providers are unavailable: the plugin system has not been initialized.";
                }
                else if (clip.EffectProviders is { Length: > 0 })
                {
                    var restored = EffectBindingHelper.MigrateToEffectProviders(clip.EffectProviders, null);
                    effectProviders.AddRange(restored.Values.Select(p => (p, false)));
                }
                else
                {
                    var restored = EffectBindingHelper.MigrateToEffectProviders(null, clip.EffectBundles);
                    effectProviders.AddRange(restored.Values.Select(p => (p, true)));
                }
            }
        }
        catch (Exception ex)
        {
            providerLoadError = $"Failed to load effect providers: {ex.Message}";
        }

        var sortedProviders = effectProviders
            .OrderBy(x => x.Provider.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Provider.TypeName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Provider.Id)
            .ToList();

        layout.Children.Add(new Label
        {
            Text = SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources?.Tabs_Effect ?? "Effect",
            FontSize = 13,
            FontAttributes = FontAttributes.Bold,
            Margin = new Thickness(0, 8, 0, 0)
        });

        if (providerLoadError is not null)
        {
            layout.Children.Add(new Label
            {
                Text = providerLoadError,
                FontSize = 11,
                TextColor = Colors.IndianRed,
                LineBreakMode = LineBreakMode.CharacterWrap
            });
        }
        else if (sortedProviders.Count == 0)
        {
            layout.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_ClipMgnt_NoData,
                FontSize = 11,
                Opacity = 0.75
            });
        }
        else
        {
            foreach (var item in sortedProviders)
            {
                var provider = item.Provider;
                var providerInfo = new Label
                {
                    Text = BuildStandaloneEffectProviderSummary(provider, item.MigratedFromBundle),
                    FontSize = 11,
                    LineBreakMode = LineBreakMode.CharacterWrap,
                    Opacity = 0.9
                };

                var deleteProviderButton = new Button
                {
                    Text = Localized.DraftPage_ContextMenu_Delete,
                    BackgroundColor = Colors.OrangeRed,
                    FontSize = 11,
                    Padding = new Thickness(8, 4),
                    HorizontalOptions = LayoutOptions.Start
                };

                deleteProviderButton.Clicked += async (_, _) =>
                {
                    bool confirmProviderDelete = await ConfirmAsync(
                        Localized._Warn,
                        Localized.HomePage_ProjectContextMenu_Delete_Confirm0($"'{provider.Name}' ({provider.TypeName}@'{clip.Name}')"));
                    if (!confirmProviderDelete)
                    {
                        return;
                    }

                    if (!RemoveStandaloneEffectProvider(clip, provider.Id))
                    {
                        await ShowInfoAsync("Effect provider not found.");
                        return;
                    }

                    SetEditableClipDtos(draft, clips);
                    await SaveJsonProjectDataAsync(draft, assets, Localized._Done);
                    tabView.SelectedItem.Content = BuildClipAndAssetManageTab();
                };

                var providerCard = new VerticalStackLayout
                {
                    Spacing = 4,
                    Padding = new Thickness(8, 6),
                    BackgroundColor = new Color(1f, 1f, 1f, 0.03f),
                    Children = { providerInfo, deleteProviderButton }
                };
                layout.Children.Add(providerCard);
            }
        }

        var providerIdSet = new HashSet<Guid>(effectProviders.Select(x => x.Provider.Id));
        var standaloneEffects = (clip.Effects ?? [])
            .Select((effect, idx) => new { Effect = effect, Index = idx })
            .Where(x => !IsEffectBoundToExistingProvider(x.Effect, providerIdSet))
            .OrderBy(x => x.Effect.Index)
            .ThenBy(x => x.Effect.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Index)
            .ToList();

        layout.Children.Add(new Label
        {
            Text = SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources?.Tabs_Effect_Classic ?? "Classic effect",
            FontSize = 13,
            FontAttributes = FontAttributes.Bold,
            Margin = new Thickness(0, 8, 0, 0)
        });

        if (standaloneEffects.Count == 0)
        {
            layout.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_ClipMgnt_NoData,
                FontSize = 11,
                Opacity = 0.75
            });
        }
        else
        {
            foreach (var item in standaloneEffects)
            {
                int effectArrayIndex = item.Index;
                var effectInfo = new Label
                {
                    Text = BuildStandaloneEffectSummary(item.Effect),
                    FontSize = 11,
                    LineBreakMode = LineBreakMode.CharacterWrap,
                    Opacity = 0.9
                };

                var deleteEffectButton = new Button
                {
                    Text = Localized.DraftPage_ContextMenu_Delete,
                    BackgroundColor = Colors.IndianRed,
                    FontSize = 11,
                    Padding = new Thickness(8, 4),
                    HorizontalOptions = LayoutOptions.Start
                };

                deleteEffectButton.Clicked += async (_, _) =>
                {
                    bool confirmEffectDelete = await ConfirmAsync(
                        Localized._Warn,
                        Localized.HomePage_ProjectContextMenu_Delete_Confirm0($"'{item.Effect.Name}' ({item.Effect.TypeName}@'{clip.Name}')"));
                    if (!confirmEffectDelete)
                    {
                        return;
                    }

                    if (!RemoveStandaloneEffectAt(clip, effectArrayIndex))
                    {
                        await ShowInfoAsync("Standalone effect not found.");
                        return;
                    }

                    SetEditableClipDtos(draft, clips);
                    await SaveJsonProjectDataAsync(draft, assets, Localized._Done);
                    tabView.SelectedItem.Content = BuildClipAndAssetManageTab();
                };

                var effectCard = new VerticalStackLayout
                {
                    Spacing = 4,
                    Padding = new Thickness(8, 6),
                    BackgroundColor = new Color(1f, 1f, 1f, 0.03f),
                    Children = { effectInfo, deleteEffectButton }
                };
                layout.Children.Add(effectCard);
            }
        }

        layout.Children.Add(new Grid
        {
            ColumnDefinitions =
            [
                new ColumnDefinition { Width = GridLength.Star },
                new ColumnDefinition { Width = GridLength.Star }
            ],
            Children =
            {
                saveButton,
                deleteButton
            }
        });
        Grid.SetColumn(deleteButton, 1);

        saveButton.Clicked += async (_, _) =>
        {
            if (!TryReadEntryUInt(trackEntry.Text, out uint newTrack)
                || !TryReadEntryUInt(startFrameEntry.Text, out uint startFrame)
                || !TryReadEntryUInt(lengthEntry.Text, out uint duration)
                || !TryReadEntryInt(targetXEntry.Text, out int newTargetX)
                || !TryReadEntryInt(targetYEntry.Text, out int newTargetY)
                || !TryReadEntryInt(targetWEntry.Text, out int newTargetW)
                || !TryReadEntryInt(targetHEntry.Text, out int newTargetH))
            {
                await ShowInfoAsync("Invalid number in clip fields.");
                return;
            }

            clip.Name = string.IsNullOrWhiteSpace(nameEntry.Text) ? clip.Name : nameEntry.Text.Trim();
            clip.LayerIndex = newTrack;
            clip.SubLayerIndex = newTrack;
            clip.StartFrame = startFrame;
            clip.Duration = Math.Max(1u, duration);
            clip.TargetX = newTargetX;
            clip.TargetY = newTargetY;
            clip.TargetWidth = Math.Max(0, newTargetW);
            clip.TargetHeight = Math.Max(0, newTargetH);

            SetEditableClipDtos(draft, clips);
            await SaveJsonProjectDataAsync(draft, assets, $"Clip updated: {clip.Name}");
            tabView.SelectedItem.Content = BuildClipAndAssetManageTab();
        };



        deleteButton.Clicked += async (_, _) =>
        {
            bool confirm = await ConfirmAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm0(clip.Name));
            bool confirm2 = confirm && (await ConfirmAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm1(clip.Name)));
            bool confirm3 = confirm2 && (await PromptAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm2Input(clip.Name)) == "yes");
            if (!confirm3)
            {
                return;
            }

            int removed = RemoveStandaloneClipWithDependents(draft, clip.Id);
            if (removed <= 0)
            {
                await ShowInfoAsync("Clip not found.");
                return;
            }

            await SaveJsonProjectDataAsync(draft, assets, $"Deleted clip: {clip.Name}");
            tabView.SelectedItem.Content = BuildClipAndAssetManageTab();
        };


        frame.Content = layout;
        return frame;
    }

    private static bool RemoveStandaloneEffectAt(ClipDraftDTO clip, int effectArrayIndex)
    {
        if (clip.Effects is null || effectArrayIndex < 0 || effectArrayIndex >= clip.Effects.Length)
        {
            return false;
        }

        var effects = clip.Effects.ToList();
        effects.RemoveAt(effectArrayIndex);
        clip.Effects = effects.Count == 0 ? null : effects.ToArray();
        return true;
    }

    /// <summary>
    /// Removes an <see cref="IEffectProvider"/> from the clip's provider-native JSON array.
    /// The provider's output binding is cleared as well (a provider being the final output would
    /// otherwise leave a dangling final-output marker in the stored configuration).
    /// </summary>
    private static bool RemoveStandaloneEffectProvider(ClipDraftDTO clip, Guid providerId)
    {
        if (clip.EffectProviders is not { Length: > 0 } || providerId == Guid.Empty)
        {
            return false;
        }

        var providers = clip.EffectProviders.ToList();
        int removeIndex = providers.FindIndex(p => p.Id == providerId);
        if (removeIndex < 0)
        {
            return false;
        }

        providers.RemoveAt(removeIndex);
        if (providers.Count > 0)
        {
            string removedId = providerId.ToString();
            foreach (var provider in providers)
            {
                if (provider.AnchorsBindingState is { } state
                    && state.TryGetValue(EffectProviderAnchorExtensions.OutputKey, out var output)
                    && output == removedId)
                {
                    state[EffectProviderAnchorExtensions.OutputKey] = IEffectProvider.NoConnectionGUID.ToString();
                }
            }
        }
        clip.EffectProviders = providers.Count == 0 ? null : providers.ToArray();
        return true;
    }

    private static bool IsEffectBoundToExistingProvider(EffectAndMixtureJSONStructure effect, HashSet<Guid> providerIds)
    {
        if (effect is null || string.IsNullOrWhiteSpace(effect.BindedEffectGroupID))
        {
            return false;
        }

        return Guid.TryParse(effect.BindedEffectGroupID.Trim(), out var gid) && providerIds.Contains(gid);
    }

    private static string BuildStandaloneEffectSummary(EffectAndMixtureJSONStructure effect)
    {
        int parameterCount = effect.Parameters?.Count ?? 0;
        string bindingId = string.IsNullOrWhiteSpace(effect.BindedEffectGroupID) ? "(none)" : effect.BindedEffectGroupID;
        return $"Name: {effect.Name} | ClipType: {effect.TypeName} | Index: {effect.Index} | Enabled: {effect.Enabled}\n"
             + $"Implement: {effect.ImplementType} | Params: {parameterCount} | BindedEffectProvidingSystemID: {bindingId}";
    }

    /// <summary>
    /// Builds a read-only summary of an <see cref="IEffectProvider"/> instance for the standalone
    /// clip-management card. <paramref name="migratedFromBundle"/> marks providers restored from a
    /// legacy effect data so the UI can hint that they are still on the old format.
    /// </summary>
    private static string BuildStandaloneEffectProviderSummary(IEffectProvider provider, bool migratedFromBundle)
    {
        if (provider is null) return "(null provider)";

        int parameterCount = provider.Fields?.Count ?? 0;
        int bindingCount = provider.AnchorsBindingState?.Count ?? 0;
        string target = provider.Target.ToString();
        string input = provider.GetMainInputSource();
        string inputDisplay = input == IEffectProvider.InputAnchorGUID.ToString()
            ? "Source"
            : input == IEffectProvider.NoConnectionGUID.ToString()
                ? "(none)"
                : input;
        string output = provider.IsFinalOutputSource() ? "Final" : "(none)";
        string legacyHint = migratedFromBundle ? " [from legacy bundle]" : string.Empty;
        return $"Name: {provider.Name} | Type: {provider.TypeName} | Id: {provider.Id} | Enabled: {provider.Enabled}\n"
             + $"Target: {target} | Input: {inputDisplay} | Output: {output} | Fields: {parameterCount} | Bindings: {bindingCount}{legacyHint}";
    }

    private View BuildStandaloneAssetEditorCard(AssetItem asset, DraftStructureJSON draft, List<ClipDraftDTO> clips, List<AssetItem> assets, string projectRoot)
    {
        string assetId = asset.AssetId ?? string.Empty;
        int usedByClipCount = string.IsNullOrWhiteSpace(assetId)
            ? 0
            : clips.Count(c => IsClipReferencingAsset(c, asset, projectRoot));

        var frame = new Border
        {
            Padding = new Thickness(10),
            Margin = new Thickness(0, 4),
            Stroke = Colors.Gray,
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Background = new SolidColorBrush(Colors.Transparent)
        };

        var label = new Label
        {
            Text = $"{asset.Name} | {assetId}",
            FontAttributes = FontAttributes.Bold,
            FontSize = 13
        };

        var pathLabel = new Label
        {
            Text = asset.Path,
            FontSize = 11,
            Opacity = 0.75,
            LineBreakMode = LineBreakMode.CharacterWrap
        };

        var usageLabel = new Label
        {
            Text = Localized.DraftSettingPage_Tab_ClipMgnt_ReferenceBy(usedByClipCount),
            FontSize = 12,
            Opacity = 0.85
        };

        var deleteButton = new Button
        {
            Text = Localized.DraftPage_ContextMenu_Delete,
            BackgroundColor = usedByClipCount > 0 ? Colors.OrangeRed : Colors.IndianRed
        };

        deleteButton.Clicked += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(assetId))
            {
                await ShowInfoAsync("AssetId is empty.");
                return;
            }

            var referencedClipIds = clips
                .Where(c => IsClipReferencingAsset(c, asset, projectRoot))
                .Select(c => c.Id)
                .Distinct()
                .ToList();

            bool confirm = await ConfirmAsync(
                Localized._Warn,
                referencedClipIds.Count > 0
                    ? Localized.DraftSettingPage_Tab_ClipMgnt_DeleteAssetReferenced(asset.Name, referencedClipIds.Count)
                    : Localized.HomePage_ProjectContextMenu_Delete_Confirm0(asset.Name));
            if (referencedClipIds.Count < 0)
            {
                if (!confirm) return;
                if ((await PromptAsync(
                       Localized._Warn,
                       Localized.HomePage_ProjectContextMenu_Delete_Confirm2(asset.Name)))?.Trim() != "yes")
                    return;
            }
            else
            {
                if (confirm && (await PromptAsync(
                   Localized._Warn,
                   Localized.DraftSettingPage_Tab_ClipMgnt_DeleteAssetReferenced_Warn2(asset.Name, string.Join(Environment.NewLine, clips.Where(c => IsClipReferencingAsset(c, asset, projectRoot)).Select(c => $"- {c.Name}").ToList()))))?.Trim() == "yes")
                {
                    foreach (var clipId in referencedClipIds)
                    {
                        RemoveStandaloneClipWithDependents(draft, clipId);
                    }
                }
                else
                {
                    if ((await PromptAsync(
                       Localized._Warn,
                       Localized.HomePage_ProjectContextMenu_Delete_Confirm2(asset.Name)))?.Trim() != "yes")
                        return;
                }
            }

            assets.RemoveAll(a => string.Equals(a.AssetId, assetId, StringComparison.OrdinalIgnoreCase));

            await SaveJsonProjectDataAsync(draft, assets, $"Deleted asset: {asset.Name}");
            tabView.SelectedItem.Content = BuildClipAndAssetManageTab();
        };

        var layout = new VerticalStackLayout { Spacing = 5 };
        layout.Children.Add(label);
        layout.Children.Add(pathLabel);
        layout.Children.Add(usageLabel);
        layout.Children.Add(deleteButton);
        frame.Content = layout;
        return frame;
    }

    #endregion

    #region helpers



    private bool TryLoadJsonProjectData(out ProjectJSONStructure project, out DraftStructureJSON draft, out List<AssetItem> assets, out string projectRoot, out string error)
    {
        projectRoot = ResolveJsonProjectRoot();
        try
        {
            var result = MaintainAsync(ProjectMaintenanceOperation.ReadWorkspace).AsTask().GetAwaiter().GetResult();
            project = ReadResult<ProjectJSONStructure>(result.State!.ProjectJson);
            draft = ReadResult<DraftStructureJSON>(result.State.TimelineJson);
            assets = ReadResult<List<AssetItem>>(result.State.AssetsJson);
            _workspaceRevision = result.Revision;
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            project = null!;
            draft = null!;
            assets = [];
            error = ex.Message;
            return false;
        }
    }

    private async Task SaveJsonProjectDataAsync(DraftStructureJSON draft, List<AssetItem> assets, string changeReason)
    {
        await MaintenanceClient.MaintainProjectAsync(new()
        {
            Operation = ProjectMaintenanceOperation.SaveWorkspace,
            ExpectedRevision = _workspaceRevision,
            Json = JsonSerializer.Serialize(draft, DraftPage.DraftJSONOption),
            AssetsJson = JsonSerializer.Serialize(assets, DraftPage.DraftJSONOption),
            Reason = changeReason
        });
    }

    private static List<ClipDraftDTO> GetEditableClipDtos(DraftStructureJSON draft)
    {
        var result = new List<ClipDraftDTO>();
        foreach (var clipObj in draft.Clips ?? Array.Empty<object>())
        {
            ClipDraftDTO? dto = clipObj switch
            {
                ClipDraftDTO c => c,
                System.Text.Json.JsonElement je => System.Text.Json.JsonSerializer.Deserialize<ClipDraftDTO>(je.GetRawText(), DraftPage.DraftJSONOption),
                _ => null
            };

            if (dto is not null)
            {
                result.Add(dto);
            }
        }

        return result;
    }





    private static void SetEditableClipDtos(DraftStructureJSON draft, IEnumerable<ClipDraftDTO> clips)
    {
        draft.Clips = clips.ToArray();
    }





    private static bool IsRealClipId(Guid clipId)
        => clipId != Guid.Empty;

    private static int RemoveStandaloneClipWithDependents(DraftStructureJSON draft, Guid clipId)
    {
        if (clipId == Guid.Empty)
        {
            return 0;
        }

        var clips = GetEditableClipDtos(draft);
        var idsToDelete = new HashSet<Guid>
        {
            clipId,
        };

        foreach (var clip in clips)
        {
            if (clip.ClipType != ClipMode.TransformClip)
            {
                continue;
            }

            bool linkedByPrev = clip.MetaData?.TryGetValue("transformPrevId", out var prev) == true
                && Guid.TryParse(prev?.ToString(), out var prevGuid) && prevGuid == clipId;
            bool linkedByNext = clip.MetaData?.TryGetValue("transformNextId", out var next) == true
                && Guid.TryParse(next?.ToString(), out var nextGuid) && nextGuid == clipId;

            if (linkedByPrev || linkedByNext)
            {
                idsToDelete.Add(clip.Id);
            }
        }

        int before = clips.Count;
        clips.RemoveAll(c => idsToDelete.Contains(c.Id));
        SetEditableClipDtos(draft, clips);
        return before - clips.Count;
    }

    private bool IsClipReferencingAsset(ClipDraftDTO clip, AssetItem asset, string projectRoot)
    {
        if (clip is null || asset is null)
        {
            return false;
        }

        string source = clip.FilePath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        string assetId = asset.AssetId?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(assetId) && source.StartsWith("$", StringComparison.Ordinal))
        {
            return string.Equals(source[1..], assetId, StringComparison.OrdinalIgnoreCase);
        }

        if (string.IsNullOrWhiteSpace(asset.Path) || string.IsNullOrWhiteSpace(projectRoot))
        {
            return false;
        }

        try
        {
            string clipPath = source;
            if (!System.IO.Path.IsPathRooted(clipPath))
            {
                clipPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(projectRoot, clipPath));
            }

            string assetPath = asset.Path;
            if (!System.IO.Path.IsPathRooted(assetPath))
            {
                assetPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(projectRoot, assetPath));
            }

            return string.Equals(clipPath, assetPath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }





    private async void UpgradePlaceResizeButton_Clicked(object? sender, EventArgs e)
    {
        try
        {
            parent.SetStateBusy(Localized.DraftPage_ApplyingChanges);

            var clips = parent.Clips.Values
                .ToList();

            int migratedCount = 0;
            int failedCount = 0;

            foreach (var clip in clips)
            {
                try
                {
                    var dto = DraftImportAndExportHelper.ExportClipElementFromDraftPage(parent, clip, wrapSoundtrackAsClip: false);
                    if (dto == null || !HasLegacyPlaceResizeEffects(dto))
                    {
                        continue;
                    }

                    DraftImportAndExportHelper.MigrateLegacyPlaceResizeToTargetRect(dto, parent.ProjectInfo);

                    clip.TargetWidth = dto.TargetWidth;
                    clip.TargetHeight = dto.TargetHeight;
                    clip.TargetX = dto.TargetX;
                    clip.TargetY = dto.TargetY;
                    clip.ExtraData = dto.MetaData?.ToDictionary(kv => kv.Key, kv => kv.Value) ?? new Dictionary<string, object>();
                    clip.Effects = dto.Effects?.ToDictionary(
                        effect => string.IsNullOrWhiteSpace(effect.Name) ? $"Effect-{Guid.NewGuid()}" : effect.Name,
                        effect => PluginManager.CreateEffect(effect, parent.ProjectInfo.RelativeWidth, parent.ProjectInfo.RelativeHeight))
                        ?? new Dictionary<string, IEffect>();

                    migratedCount++;
                }
                catch
                {
                    failedCount++;
                }
            }

            if (migratedCount > 0)
            {
                var draft = DraftImportAndExportHelper.ExportFromDraftPage(parent, includeUiOnlyClips: false);
                parent.ProjectDuration = Math.Max(draft.Duration, draft.AudioDuration);

                await parent.ClipEditor.UpdateClips(parent.Clips);
                parent.ClipEditor.SetCurrentFrame((uint)Math.Max(0, parent.CurrentFrame));
                await parent.UpdatePreviewDraftAsync(draft);
                parent.DynamicPreviewProvider.SetClips(parent.previewer.Clips);
                await parent.Save();
            }

            if (failedCount > 0)
            {
                parent.SetStateFail();
                parent.SetStatusText(Localized.DraftSettingPage_Tab_Compatibility_UpgradePlaceResize_OK(migratedCount, failedCount));
                return;
            }

            if (migratedCount == 0)
            {
                parent.SetStateOK(Localized.DraftSettingPage_Tab_Compatibility_UpgradePlaceResize_OK(-1, 0));
                return;
            }

            parent.SetStateOK(Localized.DraftSettingPage_Tab_Compatibility_UpgradePlaceResize_OK(migratedCount, 0));
        }
        catch (Exception ex)
        {
            parent.SetStateFail();
            parent.SetStatusText(Localized._ExceptionTemplate(ex));
        }
    }

    private static bool HasLegacyPlaceResizeEffects(ClipDraftDTO dto)
        => dto.Effects?.Any(IsLegacyPlaceOrResizeEffect) == true;

    private static bool IsLegacyPlaceOrResizeEffect(EffectAndMixtureJSONStructure effect)
    {
        if (string.Equals(effect.Name, "__Internal_Place__", StringComparison.Ordinal)
            || string.Equals(effect.Name, "__Internal_Resize__", StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(effect.Name))
        {
            return false;
        }

        return string.Equals(effect.TypeName, "Place", StringComparison.OrdinalIgnoreCase)
            || string.Equals(effect.TypeName, "Resize", StringComparison.OrdinalIgnoreCase);
    }



    #endregion
}
