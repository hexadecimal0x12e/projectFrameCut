using CommunityToolkit.Maui;
using CommunityToolkit.Maui.Extensions;
using CommunityToolkit.Maui.Views;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Graphics.Text;
using Microsoft.Maui.Layouts;
using Microsoft.Maui.Platform;
using projectFrameCut.ApplicationAPIBase.Effect;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Plugins;
using projectFrameCut.ApplicationAPIBase.Text;
using projectFrameCut.ApplicationAPIBase.Views.MarkdownToXAML.Codeblock;
using projectFrameCut.ApplicationAPIBase.Views.MultiWindowView;
using projectFrameCut.ApplicationAPIBase.Views.Pickers;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.ApplicationPluginBase.Effect;
using projectFrameCut.Asset;
using projectFrameCut.Controls;
using projectFrameCut.Converters;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Editing;
using projectFrameCut.InteractableEditor;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.ClipsAndTracks.Text;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel;
using static projectFrameCut.ApplicationAPIBase.Helpers.TextHelper;
using ContentView = Microsoft.Maui.Controls.ContentView;
using CornerRadius = Microsoft.Maui.CornerRadius;
using DataTemplate = Microsoft.Maui.Controls.DataTemplate;
using Environment = System.Environment;
using GridLength = Microsoft.Maui.GridLength;
using GridUnitType = Microsoft.Maui.GridUnitType;
using Switch = Microsoft.Maui.Controls.Switch;
using TextAlignment = Microsoft.Maui.TextAlignment;
using Thickness = Microsoft.Maui.Thickness;

#if WINDOWS
using Microsoft.UI.Xaml;

#endif

#if IOS
using projectFrameCut.Platforms.iOS;

#endif

namespace projectFrameCut.DraftStuff
{
    public partial class ClipInfoBuilder
    {
        #region effect
        public static void RebuildAllEffects(ClipElementUI clip, bool diag = false)
        {
            clip.EffectProviders ??= new();
            if (clip.ClipType == ClipMode.MarkingClip && RenderOutputClip.IsRenderOutputMarker(clip.TypeName))
                RenderOutputProvider.EnsureComposition(clip.EffectProviders);
            else
                RenderOutputProvider.Ensure(clip.EffectProviders);
            EffectGroupBindingGuard.Synchronize(clip);
            if (clip.Effects?.TryGetValue(InternalRotationID, out var rotation) == true && rotation.TypeName == "Rotation")
            {
                if (rotation.Enabled) clip.Rotation += ReadEffectFloatParameter(rotation, "Angle", 0);
                clip.Rotation = VideoClipRotation.Normalize(clip.Rotation);
                clip.Effects.Remove(InternalRotationID);
                Log($"Migrated rotation for clip {clip.Id}: {clip.Rotation} degrees.");
            }
            var effects = EffectBindingHelper.RebuildAllEffects(clip.EffectProviders, clip.Effects, extraData: clip.ExtraData);
            if (effects != null) clip.Effects = effects;
        }

        public Task<View> BuildEffectTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
            => BuildEffectStageTab(clip, handler, null);

        public async Task<View> BuildEffectStageTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler, EffectStage? selectedStage)
        {
            ArgumentNullException.ThrowIfNull(clip);
            EffectStageUI.Resolve(clip, page);
            if (selectedStage is null)
            {
                var items = new List<TabbedViewItem>();
                foreach (var stage in clip.SupportedStages.Where(s => s != EffectStage.SourceReplacement))
                    items.Add(new TabbedViewItem
                    {
                        Header = EffectStageUI.Name(stage),
                        Tag = stage.ToString(),
                        LazyAsyncContentFactory = () => BuildEffectStageTab(clip, handler, stage)
                    });
                int selectedIndex = Math.Max(0, items.FindIndex(item => item.Tag == clip.ExtraData.GetValueOrDefault("__EffectStageTab__")?.ToString()));
                if (page.IsGuiRpcRequest && items.Count > 0) await LoadTabContentAsync(items[selectedIndex]);
                var tabs = new CompactTabView
                {
                    SelectedIndex = selectedIndex,
                    TabItems = new(items),
                };
                tabs.OnTabSwitched += (_, item) => RunPanelAction(() => clip.ExtraData["__EffectStageTab__"] = item.Tag);
                return tabs;
            }
            return (await BuildEffectStagePanel(clip, handler, selectedStage.Value)).BuildWithScrollView();
        }

        private async Task<PropertyPanelBuilder> BuildEffectStagePanel(ClipElementUI clip,
            EventHandler<PropertyPanelPropertyChangedEventArgs> handler, EffectStage stage)
        {
            var sw = Stopwatch.StartNew();
            PropertyPanelBuilder ppb = new();
            var snapshot = await RequestEffectPanelAsync(clip, stage, null);
            if (snapshot is null || !snapshot.Available)
            {
                ppb.AddText(new Label
                {
                    Text = snapshot is null
                        ? PPLocalizedResources.ClipFallback_IncorrectConfiguredEffect_General
                        : snapshot.UnavailableReason ?? "Effect editing is unavailable.",
                    TextColor = Colors.OrangeRed, LineBreakMode = LineBreakMode.WordWrap
                });
                if (snapshot?.Diagnostics.Count > 0)
                {
                    ppb.AddText(new Label
                    {
                        Text = string.Join(Environment.NewLine, snapshot.Diagnostics.Select(d => $"⚠ [{d.Code}] {d.Message}")),
                        TextColor = Colors.OrangeRed, FontAttributes = FontAttributes.Bold,
                        LineBreakMode = LineBreakMode.WordWrap
                    });
                }
                AppendLocalEffectRecovery(ppb, clip, handler);
                AppendClearAllEffectsButton(ppb, clip, handler);
                return ppb;
            }

            if (snapshot.Diagnostics.Count > 0)
            {
                ppb.AddText(new Label
                {
                    Text = string.Join(Environment.NewLine, snapshot.Diagnostics.Select(d => $"⚠ [{d.Code}] {d.Message}")),
                    TextColor = Colors.OrangeRed, FontAttributes = FontAttributes.Bold,
                    LineBreakMode = LineBreakMode.WordWrap
                });
                ppb.AddSeparator();
            }

            ppb.AddButton(PPLocalizedResources.EffectBind_Title, async (s, e) => await RunPanelActionAsync(async () =>
            {
                try
                {
                    var bindView = new DraftEffectBindingView();
                    bindView.LoadStage(clip, page, showAllEffect, stage);
                    bindView.EffectProvidersChanged += () =>
                        RunPanelAction(() => handler?.Invoke(ppb, new PropertyPanelPropertyChangedEventArgs("__EFFECT_BINDING_CHANGED__", clip, null)));
                    bool completed = false;
                    async Task CompleteEditing()
                    {
                        if (completed) return;
                        completed = true;
                        try
                        {
                            await bindView.CompleteEditingAsync();
                        }
                        catch (Exception ex) { Log(ex, $"Close effect binding editor for {clip.Id}", this); }
                    }
                    if (page.IsMobileForm)
                    {
                        page.Popup.Content = bindView;
                        void OnPopupChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => RunPanelAction(() =>
                        {
                            if (args.PropertyName != Border.ContentProperty.PropertyName || ReferenceEquals(page.Popup.Content, bindView)) return;
                            page.Popup.PropertyChanged -= OnPopupChanged;
                            _ = CompleteEditing();
                        });
                        page.Popup.PropertyChanged += OnPopupChanged;
                    }
                    else
                    {
                        var v = new ApplicationAPIBase.Views.MultiWindowView.MultiWindowItem
                        {
                            Title = PPLocalizedResources.EffectBindView_Title(clip.DisplayName),
                            Content = bindView,
                            IsPopOutVisible = true
                        };
                        page.MainMultiWindowView.AddWindow(v);
                        v.Maximize();
                        v.Focus();
                        v.CloseClicked += async (s, e) => await RunPanelActionAsync(async () =>
                        {
                            if (!e.Cancel) await CompleteEditing();
                        });
                        bindView.Unloaded += (_, _) => RunPanelAction(() => bindView.Dispatcher.Dispatch(async () => await RunPanelActionAsync(async () =>
                        {
                            if (v.Parent is null && !v.IsInStandaloneWindowMode) await CompleteEditing();
                        })));
                    }
                }
                catch (Exception ex)
                {
                    Log(ex, $"Show effect binding view for {clip.DisplayName}", this);
                    await page.DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
                    if (Debugger.IsAttached) throw;
                }

            }));
            var localizedProviderNames = EffectServices.GetLocalizedEffectProviderNames(CapabilityCatalog, "", false);
            var displayProviders = MaterializePanelProviders(clip, snapshot);
            var inputSources = new Dictionary<(Guid ProviderId, string Display), string>();
            foreach (var entry in snapshot.Providers)
            {
                if (!displayProviders.TryGetValue(entry.Id, out var bundleInstance) || bundleInstance is null) continue;
                var bundleId = entry.Id;
                var locedName = localizedProviderNames.GetValueOrDefault(bundleInstance.TypeName, bundleInstance.TypeName);
                var locedType = bundleInstance.TypeOfEffect switch
                {
                    Shared.EffectType.ContinuousEffect => PPLocalizedResources.Effect_ContinuousEffect,
                    Shared.EffectType.AudioContinuousEffect => PPLocalizedResources.Effect_ContinuousEffect,
                    (EffectType)2 => PPLocalizedResources.Effect_BindableArgsEffect,
                    (EffectType)5 => PPLocalizedResources.Effect_BindableArgsEffect,
                    Shared.EffectType.VectorPictureEffect => Localized.Effect_VectorPictureEffect,
                    Shared.EffectType.VectorComponentEffect => Localized.Effect_VectorComponentEffect,
                    Shared.EffectType.TextEffect => PPLocalizedResources.Effect_TextEffect,
                    Shared.EffectType.ContinuousTextEffect => PPLocalizedResources.Effect_ContinuousTextEffect,
                    Shared.EffectType.ClipPositionProvider => Localized.EffectType_ClipPosition,
                    _ => PPLocalizedResources.Effect_GeneralEffect,
                };
                if (string.IsNullOrWhiteSpace(bundleInstance.Name)) bundleInstance.Name = locedName;

                if (entry.Id != snapshot.Providers[0].Id) ppb.AddSeparator();
                try
                {
                    var bundleUI = EffectServices.GetUIProvider(bundleInstance);
                    if (bundleUI is IBindingHostHolder bundleBindingHostHolder)
                    {
                        bundleBindingHostHolder.BindingHost = new ClipBindingHost(clip, bundleInstance, page,
                            onChanged: () =>
                            {
                                if (ReferenceEquals(bundleInstance, displayProviders.GetValueOrDefault(bundleId))
                                    && entry.IsPlaceholder && !TryMaterializeMixturePlaceholder(clip, bundleInstance))
                                {
                                    handler?.Invoke(ppb, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                                    return;
                                }
                                RebuildAllEffects(clip);
                                handler?.Invoke(ppb, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                            });
                    }

                    var bundlePpb = bundleUI.CreateUI(bundleInstance);
                    ppb.AddText(new TitleAndDescriptionLineLabel(locedName, locedType));
                    if (entry.Diagnostics.Count > 0)
                    {
                        ppb.AddText(new Label
                        {
                            Text = string.Join(Environment.NewLine, entry.Diagnostics.Select(d => $"⚠ [{d.Code}] {d.Message}")),
                            TextColor = Colors.OrangeRed, FontAttributes = FontAttributes.Bold,
                            LineBreakMode = LineBreakMode.WordWrap
                        });
                    }
                    ppb.AddCheckbox($"Provider|{bundleId}|Enabled", PPLocalizedResources._Enabled, bundleInstance.Enabled);
                    ppb.AddEntry($"Provider|{bundleId}|Name", Localized.VectorContentEditorView_Name, bundleInstance.Name ?? locedName, locedName);

                    if (!bundleInstance.Target.HasFlag(EffectTarget.IsKeyFramed))
                    {
                        ppb.AddSeparator();
                        ppb.AddFromAnother(bundlePpb, bundleInstance);
                    }

                    AddContinuousEffectRangeUI(ppb, bundleInstance, clip, page);

                    if (bundleInstance.TypeOfEffect is EffectType.Transform or EffectType.SpeedVarianceProvider
                        or EffectType.MixtureProvider or EffectType.SourceReplacement) goto remove_btn;

                    ppb.AddSeparator();

                    string InputDisplay(EffectPanelPortOption option) => option.Kind switch
                    {
                        "NoConnection" => PPLocalizedResources.EffectBind_NoConnection,
                        "SourcePicture" => PPLocalizedResources.EffectBind_SourcePicture,
                        "FrameIndex" => PPLocalizedResources.EffectBindView_BoundSource_FrameIndex,
                        "Progress" => PPLocalizedResources.EffectBindView_BoundSource_Progress,
                        "ClipAudio" => Localized.Effect_RenderSourceAudio,
                        "ClipPosition" => Localized.Effect_RenderSourcePosition,
                        "ClipFrame" => Localized.Effect_ClipCurrentFrame,
                        "ProjectProgress" => Localized.Effect_ProjectProgress,
                        "GlobalMix" => Localized.Effect_GlobalMix,
                        _ => $"{option.ProviderName} [{option.OutputId}] ({option.ProviderId})",
                    };
                    var inAnchorProviderOptions = entry.InputOptions.Select(InputDisplay).ToList();
                    foreach (var option in entry.InputOptions)
                        inputSources[(bundleId, InputDisplay(option))] = option.SourceId;
                    var currentOption = entry.InputOptions.FirstOrDefault(o => o.SourceId == entry.CurrentInputSource);
                    var curIn = currentOption is null ? PPLocalizedResources.EffectBind_NoConnection : InputDisplay(currentOption);
                    if (!inAnchorProviderOptions.Contains(curIn)) inAnchorProviderOptions.Add(curIn);
                    if (entry.HasMainInputAnchor)
                    {
                        ppb.AddPicker($"Provider|{bundleId}|InAnchor", PPLocalizedResources.EffectBind_InputAnchor,
                            inAnchorProviderOptions.Append(PPLocalizedResources.EffectBind_NoConnection).Distinct().ToArray(), curIn);
                    }
                    foreach (var output in entry.Outputs)
                    {
                        var display = new List<string>();
                        if (output.IsFinal) display.Add(PPLocalizedResources.EffectBind_FinalResult);
                        display.AddRange(output.Targets.Select(t => $"{t.ConsumerName} [{t.FieldId}]"));
                        var current = display.Count > 0 ? string.Join("; ", display) : PPLocalizedResources.EffectBind_NoConnection;
                        if (entry.Outputs.Count == 1 && !output.IsContent) continue;
                        var options = new List<string> { current };
                        if (output.IsContent) options.Add(PPLocalizedResources.EffectBind_FinalResult);
                        options.Add(PPLocalizedResources.EffectBind_NoConnection);
                        var componentId = entry.Outputs.Count > 1
                            ? $"Provider|{bundleId}|OutAnchor|{Uri.EscapeDataString(output.OutputId)}"
                            : $"Provider|{bundleId}|OutAnchor";
                        ppb.AddPicker(componentId,
                            entry.Outputs.Count > 1
                                ? $"{PPLocalizedResources.EffectBind_OutputAnchor} ({output.OutputId})"
                                : PPLocalizedResources.EffectBind_OutputAnchor,
                            options.Distinct().ToArray(), current);
                    }

                remove_btn:
                    if (entry.CanRemove) ppb.AddButton($"Provider|{bundleId}|Remove", PPLocalizedResources.EffectProp_Remove);
                }
                catch (Exception ex)
                {
                    if (page.IsGuiRpcRequest) throw;
                    Log(ex, $"loading bundle {bundleInstance.TypeName}", this);
                    ppb.AddText(new Label { Text = $"Error loading bundle {bundleInstance.TypeName}: {ex.Message}", TextColor = Colors.Yellow });
                }
            }

            if (stage != EffectStage.Composition)
            {
                ppb.AddSeparator();
                ppb.AddText(new SingleLineLabel(PPLocalizedResources.Effect_Add_Title, 20));
                ppb.AddCustomChild(BuildAddEffectPanelFromSnapshot(clip, stage, snapshot, ppb, handler));
            }

            ppb.PropertyChanged += GuardPanelChangeAsync(async (s, e) =>
            {
                ArgumentNullException.ThrowIfNull(clip);
                if (e.Id.StartsWith(ContinuousEffectRangePropertyPrefix, StringComparison.Ordinal))
                {
                    if (Guid.TryParse(e.Id[ContinuousEffectRangePropertyPrefix.Length..], out var rangeProvider)
                        && e.Value is ValueTuple<bool, int, int> range)
                    {
                        await ApplyEffectActionAsync(clip, stage, new EffectEditAction
                        {
                            Kind = EffectEditKind.SetContinuousRange, ProviderId = rangeProvider,
                            Scoped = range.Item1, Start = range.Item2, End = range.Item3
                        }, ppb, handler);
                    }
                    return;
                }

                if (!ppb.Equals(s))
                {
                    if (s is IEffectProvider provider)
                        await ApplyFieldChangesAsync(clip, stage, provider, e, ppb, handler);
                    return;
                }

                if (!e.Id.StartsWith("Provider|")) return;
                var parts = e.Id.Split('|');
                if (parts.Length < 3 || !Guid.TryParse(parts[1], out var bundleId)) return;
                var entry = snapshot.Providers.FirstOrDefault(p => p.Id == bundleId);
                switch (parts[2])
                {
                    case "Remove":
                        await ApplyEffectActionAsync(clip, stage, new EffectEditAction
                        {
                            Kind = EffectEditKind.RemoveProvider, ProviderId = bundleId,
                        }, ppb, handler);
                        break;
                    case "Name":
                        await ApplyEffectActionAsync(clip, stage, new EffectEditAction
                        {
                            Kind = EffectEditKind.SetName, ProviderId = bundleId,
                            Name = e.Value?.ToString() ?? "",
                        }, ppb, handler);
                        break;
                    case "Enabled":
                        if (bool.TryParse(e.Value?.ToString(), out var enabled))
                            await ApplyEffectActionAsync(clip, stage, new EffectEditAction
                            {
                                Kind = EffectEditKind.SetEnabled, ProviderId = bundleId, Enabled = enabled,
                            }, ppb, handler);
                        break;
                    case "InAnchor":
                        if (inputSources.TryGetValue((bundleId, e.Value?.ToString() ?? ""), out var source))
                            await ApplyEffectActionAsync(clip, stage, new EffectEditAction
                            {
                                Kind = EffectEditKind.SetInputAnchor, ProviderId = bundleId, SourceId = source,
                            }, ppb, handler);
                        break;
                    case "OutAnchor" when entry is not null:
                        var outputId = parts.Length >= 4 ? Uri.UnescapeDataString(parts[3])
                            : entry.Outputs.FirstOrDefault()?.OutputId;
                        var isFinal = e.Value?.ToString() == PPLocalizedResources.EffectBind_FinalResult;
                        await ApplyEffectActionAsync(clip, stage, new EffectEditAction
                        {
                            Kind = EffectEditKind.SetOutputAnchor, ProviderId = bundleId,
                            OutputProviderId = isFinal ? bundleId : null,
                            OutputId = entry.Outputs.Count > 1 ? outputId : null,
                        }, ppb, handler);
                        break;
                }
            });

            ppb.AppendWhen(SettingsManager.IsBoolSettingTrue("DeveloperMode"),
                  p => p.AddSeparator()
                        .AddButton(PPLocalizedResources.EffectTab_ShowAll, (s, e) => RunPanelAction(() =>
                        {
                            showAllEffect = !showAllEffect;
                            handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                        }))
                        .AddButton(PPLocalizedResources.EffectTab_Rebuild, async (s, e) => await RunPanelActionAsync(async () =>
                        {
                            try
                            {
                                RebuildAllEffects(clip, true);
                                await page.DisplayAlertAsync(Localized._Info, SettingsManager.SettingLocalizedResources.Advanced_Success, Localized._OK);
                            }
                            catch (Exception ex)
                            {
                                if (await page.DisplayAlertAsync("Error", Localized._ExceptionTemplate(ex), "Throw", Localized._OK)) throw;
                            }
                        }))
                        .AddButton("Generate bind graph (AnchorsBindingState)", async (s, e) => await RunPanelActionAsync(async () =>
                        {
                            var graph = EffectBindingHelper.GenerateStoredMermaidDiagram(clip.EffectProviders, EffectGroupHelper.Read(clip.ExtraData));
                            await page.ShowPopupAsync(new MermaidCodeBlockRenderer().Render(graph), new PopupOptions { CanBeDismissedByTappingOutsideOfPopup = true });
                        }))
                        .AddButton("Generate bind graph (Fields)", async (s, e) => await RunPanelActionAsync(async () =>
                        {
                            var graph = EffectBindingHelper.GenerateRenderTimeMermaidDiagram(clip.EffectProviders, EffectGroupHelper.Read(clip.ExtraData));
                            await page.ShowPopupAsync(new MermaidCodeBlockRenderer().Render(graph), new PopupOptions { CanBeDismissedByTappingOutsideOfPopup = true });
                        })));

            AppendClearAllEffectsButton(ppb, clip, handler);

            Log($"Built effect panel for {clip.Id}, stage {stage}, providers {snapshot.Providers.Count}, elapsed {sw.ElapsedMilliseconds} ms.", "debug");
            return ppb;
        }

        /// <summary>
        /// 编辑 RPC 构建面板失败时，直接用本地 provider 列出可删除的 Effect 并标出能定位到的问题。
        /// 这样即使绑定图损坏导致整张效果面板无法生成，用户仍能移除有问题的 Effect 来修复。
        /// </summary>
        private void AppendLocalEffectRecovery(PropertyPanelBuilder ppb, ClipElementUI clip,
            EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            var providers = clip.EffectProviders;
            if (providers is not { Count: > 0 }) return;

            var problems = new Dictionary<Guid, List<string>>();
            void AddProblem(Guid? id, string message)
            {
                if (id is not { } key) return;
                if (!problems.TryGetValue(key, out var list)) problems[key] = list = [];
                if (!list.Contains(message)) list.Add(message);
            }

            string? failure = null;
            if (ClipInitializationFailure.IsMarked(clip.ExtraData))
            {
                failure = ClipInitializationFailure.GetDescription(clip.ExtraData);
                if (!string.IsNullOrWhiteSpace(failure))
                {
                    ppb.AddText(new Label
                    {
                        Text = failure, TextColor = Colors.OrangeRed, FontAttributes = FontAttributes.Bold,
                        LineBreakMode = LineBreakMode.WordWrap
                    });
                }
            }

            foreach (var provider in providers.Values)
            {
                try
                {
                    _ = provider.Fields;
                    _ = provider.GetOutputFields();
                }
                catch (Exception ex)
                {
                    AddProblem(provider.Id, ex.Message);
                }
                if (!string.IsNullOrWhiteSpace(failure)
                    && failure.Contains(provider.Id.ToString(), StringComparison.OrdinalIgnoreCase))
                    AddProblem(provider.Id, PPLocalizedResources.ClipFallback_IncorrectConfiguredEffect);
            }

            try
            {
                var dynamicEffects = DynamicEffectCalculation.Enabled(clip.ExtraData);
                foreach (var d in EffectBindingHelper.ValidateBindings(providers, forward: dynamicEffects))
                    AddProblem(d.ProviderId, $"[{d.Code}] {d.Message}");
            }
            catch (Exception ex)
            {
                Log(ex, $"Validate local effect providers for clip {clip.Id}", this);
                ppb.AddText(new Label
                {
                    Text = ex.Message, TextColor = Colors.OrangeRed, LineBreakMode = LineBreakMode.WordWrap
                });
            }

            var localizedNames = new Dictionary<string, string>();
            try { localizedNames = EffectServices.GetLocalizedEffectProviderNames(CapabilityCatalog, "", false); }
            catch (Exception ex) { Log(ex, "Resolve localized effect names for local recovery panel", this); }
            var ordered = providers.Values
                .OrderByDescending(p => problems.ContainsKey(p.Id))
                .ThenBy(p => p.Stage)
                .ThenBy(p => p.Name ?? "", StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (var provider in ordered)
            {
                var id = provider.Id;
                string title;
                string typeName;
                string stageName;
                try
                {
                    typeName = provider.TypeName ?? "";
                    title = string.IsNullOrWhiteSpace(provider.Name)
                        ? localizedNames.GetValueOrDefault(typeName, typeName)
                        : provider.Name;
                    stageName = provider.Stage.ToString();
                }
                catch (Exception ex)
                {
                    title = typeName = id.ToString();
                    stageName = ex.Message;
                }

                ppb.AddSeparator();
                ppb.AddText(new SingleLineLabel(title, 18));
                ppb.AddText(new Label
                {
                    Text = $"{typeName} · {stageName} · {id}", TextColor = Colors.Gray, FontSize = 11,
                    LineBreakMode = LineBreakMode.WordWrap
                });
                if (problems.TryGetValue(id, out var messages))
                {
                    ppb.AddText(new Label
                    {
                        Text = "⚠ " + string.Join(Environment.NewLine, messages),
                        TextColor = Colors.OrangeRed, FontAttributes = FontAttributes.Bold,
                        LineBreakMode = LineBreakMode.WordWrap
                    });
                }
                ppb.AddButton(PPLocalizedResources.EffectProp_Remove, (s, e) => RunPanelAction(() =>
                {
                    if (clip.EffectProviders is not { } current || !current.ContainsKey(id)) return;
                    EffectBindingHelper.RemoveProvider(current, id);
                    try
                    {
                        RebuildAllEffects(clip);
                        clip.ClearInitializationFailureIndicator();
                        Log($"Removed effect provider {id} from clip {clip.Id} through local recovery panel.");
                    }
                    catch (Exception ex)
                    {
                        ClipInitializationFailure.Mark(clip.ExtraData, "Effect initialization", ex);
                        clip.ApplyInitializationFailureIndicator();
                        Log(ex, $"Rebuild effects after removing provider {id} from clip {clip.Id}", this);
                    }
                    handler?.Invoke(ppb, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                }));
            }
        }

        private void AppendClearAllEffectsButton(PropertyPanelBuilder ppb, ClipElementUI clip,
            EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            ppb.AddSeparator();
            ppb.AddButton("清除所有效果", async (_, _) => await RunPanelActionAsync(async () =>
            {
                var confirmed = await page.DisplayAlertAsync(
                    Localized._Warn,
                    $"确定要重置片段「{clip.DisplayName}」的所有 Effect、EffectProvider 及相关 MetaData 配置数据吗？此操作仅用于诊断与恢复。",
                    Localized._Confirm,
                    Localized._Cancel);
                if (!confirmed) return;

                ResetAllEffectsAndMetadata(clip);
                handler?.Invoke(ppb, new PropertyPanelPropertyChangedEventArgs("__EFFECT_BINDING_CHANGED__", clip, null));
                handler?.Invoke(ppb, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
            }), button =>
            {
                button.BackgroundColor = Colors.IndianRed;
                button.TextColor = Colors.White;
            });
        }

        private void ResetAllEffectsAndMetadata(ClipElementUI clip)
        {
            clip.Effects = new Dictionary<string, IEffect>();
            clip.EffectProviders = new Dictionary<Guid, IEffectProvider>();
            if (clip.ExtraData is not null)
            {
                clip.ExtraData.Remove(EffectGroupHelper.MetadataKey);
                clip.ExtraData.Remove(DynamicEffectCalculation.ModeKey);
                clip.ExtraData.Remove("__EffectStageTab__");
                clip.ClearInitializationFailureIndicator();
            }
            EffectGroupBindingGuard.Capture(clip);
            try
            {
                RebuildAllEffects(clip);
                Log($"Cleared all effects, effect providers, and effect metadata for clip {clip.Id}.");
            }
            catch (Exception ex)
            {
                ClipInitializationFailure.Mark(clip.ExtraData, "Effect initialization", ex);
                clip.ApplyInitializationFailureIndicator();
                Log(ex, $"Rebuild effects after clearing all effects for clip {clip.Id}", this);
            }
        }

        /// <summary>Asks the editing backend for the effect panel model of the given clip and stage.</summary>
        private async Task<EffectPanelSnapshot?> RequestEffectPanelAsync(ClipElementUI clip, EffectStage stage, EffectEditAction? action)
        {
            if (page.EditingClient is not { } editing) return null;
            try
            {
                var providers = (clip.EffectProviders?.Values ?? Enumerable.Empty<IEffectProvider>())
                    .Select(EffectBindingHelper.SerializeProvider).ToArray();
                var range = page.GetClipFrameRange(clip);
                var request = new EffectPanelRequest
                {
                    ProvidersJson = JsonSerializer.Serialize(providers, savingOpts),
                    Stage = (int)stage,
                    ClipType = (int)clip.ClipType,
                    ShowAllEffects = showAllEffect,
                    DynamicEffects = DynamicEffectCalculation.Enabled(clip.ExtraData),
                    HasBoundSoundTrack = !string.IsNullOrWhiteSpace(clip.BindedSoundTrack),
                    SupportsNativeEffects = clip.SupportsNativeEffects,
                    ClipStartFrame = (int)Math.Min(range.Start, int.MaxValue),
                    ClipDuration = (int)Math.Min(range.Duration, int.MaxValue),
                    ActionJson = action is null ? "" : JsonSerializer.Serialize(action, savingOpts),
                    ClipId = action is null ? Guid.Empty : clip.Id,
                    Basis = action is null ? null : page.CaptureEffectEdit(clip),
                };
                EffectPanelResponse response;
                using (action is null ? (IDisposable?)null : page.BeginLocalEditingMutation())
                {
                    response = action is null
                        ? await editing.GetClipEffectPanelAsync(request)
                        : await editing.ApplyClipEffectEditAsync(request);
                    if (response.Version is { } version) page.InitializeEditingVersion(version);
                }
                if (action is not null && response.Version is { Changed: true } applied)
                    page.ScheduleHistoryRefreshAfterEdit(editing, applied);
                if (!string.IsNullOrEmpty(response.ErrorMessage)) page.SetStatusText(response.ErrorMessage);
                if (string.IsNullOrWhiteSpace(response.PanelJson)) return null;
                var snapshot = JsonSerializer.Deserialize<EffectPanelSnapshot>(response.PanelJson, EffectPanelSnapshot.JsonOptions);
                if (snapshot is not null && string.IsNullOrEmpty(response.ErrorMessage)) AdoptProviders(clip, snapshot.ProvidersJson);
                return snapshot;
            }
            catch (Exception ex)
            {
                Log(ex, $"Request effect panel for clip {clip.Id}", this);
                page.SetStatusText(ex.Message);
                return null;
            }
        }

        private static void AdoptProviders(ClipElementUI clip, string providersJson)
        {
            if (string.IsNullOrWhiteSpace(providersJson)) return;
            var structures = JsonSerializer.Deserialize<EffectProviderJSONStructure[]>(providersJson, savingOpts);
            if (structures is null) return;
            var restored = EffectBindingHelper.MigrateToEffectProviders(structures, null);
            // Keep the current state when some providers cannot be restored locally (missing plugin),
            // otherwise saving would silently drop them.
            if (restored.Count != structures.Length) return;
            clip.EffectProviders = restored;
            RebuildAllEffects(clip);
        }

        private static Dictionary<Guid, IEffectProvider> MaterializePanelProviders(ClipElementUI clip, EffectPanelSnapshot snapshot)
        {
            var result = new Dictionary<Guid, IEffectProvider>();
            var existing = clip.EffectProviders ?? [];
            foreach (var entry in snapshot.Providers)
            {
                if (existing.TryGetValue(entry.Id, out var live))
                {
                    result[entry.Id] = live;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(entry.SerializedProviderJson)) continue;
                var structure = JsonSerializer.Deserialize<EffectProviderJSONStructure>(entry.SerializedProviderJson, savingOpts);
                if (structure is null) continue;
                var restored = EffectBindingHelper.MigrateToEffectProviders([structure], null);
                if (restored.TryGetValue(structure.Id, out var provider)) result[entry.Id] = provider;
            }
            return result;
        }

        /// <summary>Submits one edit action; the backend validates, mutates and returns the canonical panel.</summary>
        private async Task ApplyEffectActionAsync(ClipElementUI clip, EffectStage stage, EffectEditAction action,
            PropertyPanelBuilder ppb, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            var snapshot = await RequestEffectPanelAsync(clip, stage, action);
            if (snapshot is not null) handler?.Invoke(ppb, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
        }

        /// <summary>
        /// Maps a UI provider component change to effect fields and forwards the raw value to the
        /// backend, which owns conversion, range validation and canonical state.
        /// </summary>
        private async Task ApplyFieldChangesAsync(ClipElementUI clip, EffectStage stage, IEffectProvider provider,
            PropertyPanelPropertyChangedEventArgs e, PropertyPanelBuilder ppb,
            EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            Dictionary<string, string> before;
            try
            {
                before = provider.Fields.ToDictionary(p => p.Key, p => JsonSerializer.Serialize(p.Value.GetGetter()(), savingOpts));
            }
            catch (Exception ex)
            {
                Log(ex, $"Read effect fields for {provider.Id}", this);
                return;
            }
            try { EffectServices.GetUIProvider(provider).HandlePropertyPanelChange(provider, e); }
            catch (Exception ex)
            {
                Log(ex, $"Apply effect field change for {provider.Id}", this);
                return;
            }

            var changes = new List<EffectEditAction>();
            foreach (var field in provider.Fields)
            {
                var value = JsonSerializer.Serialize(field.Value.GetGetter()(), savingOpts);
                if (!before.TryGetValue(field.Key, out var previous) || previous != value)
                    changes.Add(new EffectEditAction
                    {
                        Kind = EffectEditKind.SetFieldValue, ProviderId = provider.Id,
                        FieldId = field.Key, ValueJson = value,
                    });
            }
            if (changes.Count == 0) return;
            foreach (var change in changes)
                await ApplyEffectActionAsync(clip, stage, change, ppb, handler);
        }

        private View BuildAddEffectPanelFromSnapshot(ClipElementUI clip, EffectStage stage, EffectPanelSnapshot snapshot,
            PropertyPanelBuilder ppb, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            var factories = EffectServices.GetAvailableEffectProviders();
            var localizedNames = EffectServices.GetLocalizedEffectProviderNames(Environment.NewLine, true);
            var cards = new List<EffectProviderCardItem>();
            foreach (var type in snapshot.AddableProviderTypes)
            {
                if (!factories.TryGetValue(type.TypeName, out var factory)) continue;
                try
                {
                    var instance = factory();
                    var uiProvider = EffectServices.GetUIProvider(instance);
                    var displayItem = uiProvider.GetDisplayItem(instance);
                    cards.Add(new EffectProviderCardItem
                    {
                        ProviderTypeName = type.TypeName,
                        Title = localizedNames.GetValueOrDefault(type.TypeName, type.TypeName),
                        Description = uiProvider.GetLocalizedEffectDescription(instance, PluginManager.CurrentLocale),
                        Thumbnail = displayItem.Thumbnail,
                        VideoThumbnail = displayItem.VideoThumbnail,
                        EffectTypeName = GetEffectTypeName(instance),
                    });
                }
                catch
                {
                    cards.Add(new EffectProviderCardItem
                    {
                        ProviderTypeName = type.TypeName, Title = type.TypeName, Description = "",
                        Thumbnail = null,
                        EffectTypeName = GetEffectTypeName(Enum.TryParse<EffectTarget>(type.Target, out var target) ? target : 0),
                    });
                }
            }
            if (cards.Count == 0)
            {
                return new Border
                {
                    StrokeShape = new RoundRectangle { CornerRadius = 12 },
                    Stroke = new SolidColorBrush(Colors.Gray.WithAlpha(0.25f)),
                    Background = new SolidColorBrush(Colors.Transparent),
                    Padding = 12,
                    Content = new Label { Text = PPLocalizedResources.Add_Effect_None, Opacity = 0.7, FontSize = 13 }
                };
            }
            return BuildProviderPickerPanel(cards, page, null,
                typeName => _ = ApplyEffectActionAsync(clip, stage,
                    new EffectEditAction { Kind = EffectEditKind.AddProvider, TypeName = typeName }, ppb, handler));
        }

        #endregion

        #region color adjustment
        private View BuildColorAdjustmentTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            clip.Effects ??= new Dictionary<string, IEffect>();
            clip.EffectProviders ??= new Dictionary<Guid, IEffectProvider>();

            var colorAdjustProviderFactories = EffectServices.GetAvailableEffectProviders().Select(c => (c, c.Value())).Where(c => c.Item2.Target == EffectTarget.ColorAdjustment && c.Item2.TypeName != "ColorAdjustment").Select(C => C.c).ToDictionary(c => c.Key, c => c.Value);
            var localizedProviderNames = EffectServices.GetLocalizedEffectProviderNames(CapabilityCatalog, "", false);
            ColorAdjustmentEffectProvider bundle = null!;
            if (!clip.EffectProviders.TryGetValue(InternalColorAdjustmentProviderGuid, out var b) || b is not ColorAdjustmentEffectProvider cb)
            {
                bundle = new ColorAdjustmentEffectProvider() { Id = InternalColorAdjustmentProviderGuid };
            }
            else
            {
                bundle = cb;
            }

            var ppb = new PropertyPanelBuilder();
            var bundleUI = EffectServices.GetUIProvider(bundle);
            if (bundleUI is IBindingHostHolder colorProviderBindingHostHolder)
            {
                colorProviderBindingHostHolder.BindingHost = new ClipBindingHost(clip, bundle, page,
                    onChanged: () => { RebuildAllEffects(clip, false); handler?.Invoke(ppb, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null)); });
            }
            ppb.AddFromAnother(bundleUI.CreateUI(bundle), bundle);
            foreach (var item in clip.EffectProviders.Where(c => c.Value.Target == EffectTarget.ColorAdjustment && c.Value.Id != InternalColorAdjustmentProviderGuid))
            {
                var bundleId = item.Key;
                var bundleInstance = item.Value;
                var locedName = localizedProviderNames.TryGetValue(item.Value.Name, out var locName) ? locName : item.Value.TypeName;
                ppb.AddSeparator();
                ppb.AddText(new SingleLineLabel(locedName, 25));
                ppb.AddCheckbox($"Effect|{bundleId}|Enabled", PPLocalizedResources._Enabled, bundleInstance.Enabled);
                var itemUI = EffectServices.GetUIProvider(bundleInstance);
                if (itemUI is IBindingHostHolder itemBindingHostHolder)
                {
                    itemBindingHostHolder.BindingHost = new ClipBindingHost(clip, bundleInstance, page,
                        onChanged: () => { RebuildAllEffects(clip, false); handler?.Invoke(ppb, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null)); });
                }
                ppb.AddFromAnother(itemUI.CreateUI(bundleInstance), bundleInstance);
                ppb.AddButton($"Provider|{bundleId}|Remove", PPLocalizedResources.EffectProp_Remove);
            }
            ppb.AppendWhen(colorAdjustProviderFactories.Any(), c => c.AddSeparator());
            foreach (var item in colorAdjustProviderFactories)
            {
                ppb.AddCustomChild(localizedProviderNames.TryGetValue(item.Key, out var value) ? value : item.Key, new Button
                {
                    Text = Localized.DraftPage_CenterMenuBar_AddClip,
                    Command = new Command(
                        () => RunPanelAction(() =>
                        {
                            PropertyPanelPropertyChangedEventArgs.CreateAndInvoke(ppb, "AddProvider", item.Key);
                        }))
                });
            }
            ppb.PropertyChanged += GuardPanelChange((s, e) =>
            {
                if (s is IEffectProvider senderProvider)
                {
                    if (clip.EffectProviders.TryGetValue(senderProvider.Id, out var editingProvider))
                    {
                        var fieldUpdate = EffectServices.GetUIProvider(senderProvider).HandlePropertyPanelChange(senderProvider, e);
                        var updated = fieldUpdate.newParams;
                        if (fieldUpdate.newFields is not null)
                        {
                            editingProvider.Fields = fieldUpdate.newFields;
                        }
                        else if (updated is { Count: > 0 })
                        {
                            var fields = new Dictionary<string, IEffectArgumentField>();
                            foreach (var kvp in updated)
                            {
                                fields[kvp.Key] = new StaticEffectArgumentField(kvp.Value, EffectArgumentFieldType.Unknown);
                            }
                            editingProvider.Fields = fields;
                        }
                        RebuildAllEffects(clip);
                        clip.ApplySpeedRatio();
                        handler?.Invoke(s, e);
                    }
                    else
                    {
                        clip.EffectProviders[InternalColorAdjustmentProviderGuid] =
                            new ColorAdjustmentEffectProvider()
                            {
                                Id = InternalColorAdjustmentProviderGuid,
                            };
                        var cap = clip.EffectProviders[InternalColorAdjustmentProviderGuid];
                        EffectBindingHelper.AutoConnectProviderToInput(clip.EffectProviders, cap);
                        var fieldUpdate = EffectServices.GetUIProvider(senderProvider).HandlePropertyPanelChange(senderProvider, e);
                        var newParams = fieldUpdate.newParams;
                        if (fieldUpdate.newFields is not null)
                        {
                            cap.Fields = fieldUpdate.newFields;
                        }
                        else if (newParams is { Count: > 0 })
                        {
                            var fields = new Dictionary<string, IEffectArgumentField>();
                            foreach (var kvp in newParams)
                            {
                                fields[kvp.Key] = new StaticEffectArgumentField(kvp.Value, EffectArgumentFieldType.Unknown);
                            }
                            cap.Fields = fields;
                        }

                        RebuildAllEffects(clip);
                        clip.ApplySpeedRatio();
                        handler?.Invoke(s, e);
                    }
                    return;
                }
                else if (e.Id.StartsWith("Provider|"))
                {
                    var parts = e.Id.Split('|');
                    if (parts.Length >= 3)
                    {
                        Guid bundleId = new(parts[1]);
                        string action = parts[2];
                        if (!clip.EffectProviders?.ContainsKey(bundleId) ?? false) return;

                        switch (action)
                        {
                            case "Remove":
                                if (clip.EffectProviders is { } providers)
                                    EffectBindingHelper.RemoveProvider(providers, bundleId);
                                RebuildAllEffects(clip);
                                handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                                break;
                            case "Enabled":
                                if (clip.EffectProviders.TryGetValue(bundleId, out var enabledProvider))
                                {
                                    if (bool.TryParse(e.Value?.ToString(), out var enabled))
                                    {
                                        enabledProvider.Enabled = enabled;
                                        RebuildAllEffects(clip);
                                        handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                                    }
                                }
                                break;
                        }
                    }
                }
                else if (e.Id == "AddProvider")
                {
                    if (e.Value is string bundleTypeName)
                    {
                        if (colorAdjustProviderFactories.TryGetValue(bundleTypeName, out var factory))
                        {
                            var instance = factory();
                            instance.Id = Guid.NewGuid();
                            instance.DisconnectMainInput();
                            instance.SetFinalOutputSource(false);
                            clip.EffectProviders ??= new Dictionary<Guid, IEffectProvider>();
                            clip.EffectProviders[instance.Id] = instance;
                            EffectBindingHelper.AutoConnectProviderToOutput(clip.EffectProviders, instance, clip.GetEffectTarget());

                            RebuildAllEffects(clip);
                            handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                        }
                    }
                }
                handler?.Invoke(s, e);
            });

            ppb.AddButton(PPLocalizedResources.ColorAdjustment_Reset, (_, _) => RunPanelAction(() =>
            {
                if (clip.EffectProviders is { } providers)
                    EffectBindingHelper.RemoveProvider(providers, InternalColorAdjustmentProviderGuid);
                RebuildAllEffects(clip);
                handler?.Invoke(this, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
            }), (c) => c.TextColor = Color.FromArgb("#FF8080"));

            return ppb.BuildWithScrollView();
        }
        #endregion

        #region kf

        private View BuildKeyFrameTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            clip.EffectProviders ??= new Dictionary<Guid, IEffectProvider>();

            var root = new VerticalStackLayout
            {
                Spacing = 10,
                Padding = new Thickness(12, 10)
            };
            var title = new Label
            {
                Text = Localized.InteractableEditor_KeyFrame,
                FontSize = 20,
                FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#E8EEF8")
            };
            root.Children.Add(title);
            ClipPositionTuple GetCurrentClipPosition()
            {
                int width = clip.TargetWidth > 0 ? clip.TargetWidth : (int)Math.Max(1, page.ProjectInfo.RelativeWidth);
                int height = clip.TargetHeight > 0 ? clip.TargetHeight : (int)Math.Max(1, page.ProjectInfo.RelativeHeight);
                return new ClipPositionTuple(clip.TargetX, clip.TargetY, width, height, false, clip.Rotation, clip.Opacity);
            }

            bool hasAnyProvider = false;

            foreach (var kvp in clip.EffectProviders)
            {
                if (kvp.Value is not IKeyFramedEffectProvider provider)
                    continue;

                hasAnyProvider = true;
                var section = BuildKeyframeProviderSectionUI(provider, clip, GetCurrentClipPosition, handler);
                root.Children.Add(section);
            }

            if (!hasAnyProvider)
            {

                root.Children.Add(new Label
                {
                    Text = PPLocalizedResources.KeyFrame_NoSupport,
                    TextColor = Color.FromArgb("#A8B8CC"),
                    FontSize = 12,
                    LineBreakMode = LineBreakMode.WordWrap
                });
            }

            // 列出可用的支持关键帧的 Effect，供用户添加
            var allProviderFactories = EffectServices.GetAvailableEffectProviders();
            if (allProviderFactories.Count > 0)
            {
                root.Children.Add(new BoxView
                {
                    HeightRequest = 1,
                    Color = Colors.White.WithAlpha(0.1f),
                    Margin = new Thickness(0, 8)
                });

                root.Children.Add(new Label
                {
                    Text = PPLocalizedResources.KeyFrame_AddTitle,
                    FontSize = 16,
                    TextColor = Color.FromArgb("#C8C8CC"),
                    Margin = new Thickness(0, 4, 0, 8)
                });

                var addPpb = new PropertyPanelBuilder();
                root.Children.Add(BuildAddEffectPanel(
                    EffectTarget.IsKeyFramed | clip.GetEffectSelectionTarget(),
                    page,
                    allProviderFactories,
                    addPpb,
                    (s, e) =>
                    {
                        if (e.Id == "AddProvider" &&
                            addPpb.Properties.TryGetValue("NewProviderType", out var typeObj) &&
                            typeObj is string bundleTypeName &&
                            allProviderFactories.TryGetValue(bundleTypeName, out var factory))
                        {
                            var instance = factory();
                            if (!CanSelectEffectProvider(instance, EffectTarget.IsKeyFramed | clip.GetEffectSelectionTarget(), true))
                            {
                                Log($"Rejected keyframe provider {bundleTypeName} for clip {clip.Id} ({clip.ClipType}).", "warning");
                                return;
                            }
                            instance.Id = Guid.NewGuid();
                            instance.DisconnectMainInput();
                            instance.SetFinalOutputSource(false);
                            clip.EffectProviders ??= new Dictionary<Guid, IEffectProvider>();
                            clip.EffectProviders[instance.Id] = instance;
                            EffectBindingHelper.AutoConnectProviderToOutput(clip.EffectProviders, instance, clip.GetEffectTarget());
                            RebuildAllEffects(clip);
                            handler?.Invoke(this, new PropertyPanelPropertyChangedEventArgs("ProgressList", null, null));
                            // 重建标签页
                            var rebuiltTab = BuildKeyFrameTab(clip, handler);
                            if (root.Parent is ScrollView sv)
                            {
                                sv.Content = rebuiltTab;
                            }
                        }
                    },
                    showSubfix: false,
                    ignoreIsNotVisibleInNewEffectSelector: true //keyframed effect may not have visible UI but should still be addable from this panel
                ));
            }

            return new ScrollView { Content = root };
        }

        private View BuildKeyframeProviderSectionUI(
            IKeyFramedEffectProvider provider,
            ClipElementUI clip,
            Func<ClipPositionTuple> getDefaultPosition,
            EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            var section = new VerticalStackLayout { Spacing = 8, Margin = new Thickness(0, 0, 0, 8) };

            string displayName = EffectProviderHelper.L(provider.TypeName, provider.TypeName);

            var actionsRow = new HorizontalStackLayout { Spacing = 8 };
            var collapseButton = new Label
            {
                Text = "▼",
                TextColor = Color.FromArgb("#A8B8CC"),
                FontSize = 14,
                VerticalOptions = LayoutOptions.Center,
                HorizontalOptions = LayoutOptions.Start
            };
            var title = new Label
            {
                Text = displayName,
                FontSize = 20,
                FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#E8EEF8"),
                HorizontalOptions = LayoutOptions.Start
            };
            var addButton = new Button
            {
                Text = "+",
                CornerRadius = 8,
                FontAttributes = FontAttributes.Bold,
                HorizontalOptions = LayoutOptions.End
            };
            actionsRow.Children.Add(collapseButton);
            actionsRow.Children.Add(title);
            actionsRow.Children.Add(addButton);
            section.Children.Add(actionsRow);

            var listHost = new VerticalStackLayout { Spacing = 8 };
            section.Children.Add(listHost);
            var stepUI = EffectServices.GetStepUIProvider(provider);

            bool isCollapsed = false;
            var collapseTap = new TapGestureRecognizer();
            var titleTap = new TapGestureRecognizer();
            void SwitchCollpaseMode()
            {
                isCollapsed = !isCollapsed;
                collapseButton.Text = isCollapsed ? "▶" : "▼";
                listHost.IsVisible = !isCollapsed;
            }
            collapseTap.Tapped += (_, _) => RunPanelAction(() => SwitchCollpaseMode());
            titleTap.Tapped += (_, _) => RunPanelAction(() => SwitchCollpaseMode());
            collapseButton.GestureRecognizers.Add(collapseTap);
            title.GestureRecognizers.Add(titleTap);

            // Store a stable reference to the "CropList" parameter name for the notification event
            string listParamName = $"{provider.TypeName}List";

            void RebuildList()
            {
                listHost.Children.Clear();

                var steps = provider.Steps;
                if (steps.Count == 0)
                {
                    listHost.Children.Add(new Label
                    {
                        Text = PPLocalizedResources.KeyFrame_Empty,
                        TextColor = Color.FromArgb("#A8B8CC"),
                        FontSize = 12
                    });
                    listHost.Children.Add(new Button
                    {
                        Text = PPLocalizedResources.EffectProp_Remove,
                        Command = new Command(() => RunPanelAction(() =>
                        {
                            if (clip.EffectProviders is { } providers)
                                EffectBindingHelper.RemoveProvider(providers, provider.Id);
                            handler?.Invoke(this, new PropertyPanelPropertyChangedEventArgs(listParamName, null, null));
                            RebuildList();
                        })),
                        TextColor = Color.FromArgb("#FF8080")
                    });
                    return;
                }

                for (int i = 0; i < steps.Count; i++)
                {
                    int idx = i;
                    var stepInfo = steps[idx];

                    var card = new Border
                    {
                        Stroke = Colors.White.WithAlpha(0.10f),
                        StrokeShape = new RoundRectangle { CornerRadius = 10 },
                        Background = new SolidColorBrush(Color.FromArgb("#0FFFFFFF")),
                        Padding = new Thickness(10)
                    };

                    var stack = new VerticalStackLayout { Spacing = 8 };

                    var header = new Grid
                    {
                        ColumnDefinitions =
                        {
                            new ColumnDefinition(GridLength.Star),
                            new ColumnDefinition(GridLength.Auto)
                        }
                    };
                    header.Add(new Label
                    {
                        Text = PPLocalizedResources.KeyFrame_Progress(i, stepInfo.Progress),
                        FontAttributes = FontAttributes.Bold,
                        FontSize = 13,
                        TextColor = Color.FromArgb("#DDE7F3")
                    }, 0, 0);

                    var deleteButton = new Button
                    {
                        Text = "\ue9d5",
                        FontFamily = "Icons",
                        CornerRadius = 8,
                        Padding = new Thickness(10, 4),
                        TextColor = Color.FromArgb("#FF8080")
                    };
                    deleteButton.Clicked += (_, _) => RunPanelAction(() =>
                    {
                        provider.RemoveStep(idx);
                        RebuildAllEffects(clip);
                        handler?.Invoke(this, new PropertyPanelPropertyChangedEventArgs(listParamName, null, null));
                        RebuildList();
                        handler?.Invoke(this, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                    });
                    header.Add(deleteButton, 1, 0);
                    stack.Children.Add(header);

                    var stepPpb = stepUI.CreateStepUI(stepInfo);
                    var stepView = stepPpb.Build();
                    stepPpb.PropertyChanged += GuardPanelChange((s, args) =>
                    {
                        try
                        {
                            if (clip.EffectProviders?.GetValueOrDefault(provider.Id) != provider) return;
                            if (stepUI.HandleStepUIChange(stepInfo, args))
                            {
                                provider.UpdateStep(idx, stepInfo);
                                RebuildAllEffects(clip);
                                handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs(listParamName, null, null));
                                RebuildList();
                            }
                        }
                        catch (Exception ex) { Log(ex, $"Edit {provider.TypeName} keyframe", this); }
                    });
                    stack.Children.Add(stepView);
                    card.Content = stack;
                    listHost.Children.Add(card);
                }
            }

            addButton.Clicked += (_, _) => RunPanelAction(() =>
            {
                if (isCollapsed)
                {
                    isCollapsed = !isCollapsed;
                    collapseButton.Text = isCollapsed ? "▶" : "▼";
                    listHost.IsVisible = !isCollapsed;
                }
                var steps = provider.Steps;
                var step = provider.CreateStep(steps.Count == 0 ? 0 : Math.Min(1, steps.Max(s => s.Progress) + 0.1));
                if (provider.TypeName == "ProgressPlacer")
                {
                    var position = getDefaultPosition();
                    step.SetValues(new Dictionary<string, object>
                    {
                        ["TargetX"] = position.TargetX,
                        ["TargetY"] = position.TargetY,
                        ["TargetWidth"] = Math.Max(1, position.TargetWidth),
                        ["TargetHeight"] = Math.Max(1, position.TargetHeight),
                        ["Rotation"] = position.Rotation,
                        ["Opacity"] = position.Opacity,
                    });
                }
                provider.AddStep(step);
                RebuildAllEffects(clip);
                handler?.Invoke(this, new PropertyPanelPropertyChangedEventArgs(listParamName, null, null));
                RebuildList();
            });

            RebuildList();
            return section;
        }

        #endregion

        #region mixture

        private static bool TryMaterializeMixturePlaceholder(ClipElementUI clip, IEffectProvider placeholder)
        {
            clip.EffectProviders ??= new();
            if (clip.EffectProviders.TryGetValue(placeholder.Id, out var provider)) return ReferenceEquals(provider, placeholder);
            if (clip.EffectProviders.Values.Any(p => p.TypeOfEffect == EffectType.MixtureProvider)) return false;
            clip.EffectProviders[placeholder.Id] = placeholder;
            EffectBindingHelper.AutoConnectProviderToOutput(clip.EffectProviders, placeholder, clip.GetEffectTarget());
            return true;
        }

        private View BuildMixtureTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            static bool IsMixtureProvider(IEffectProvider bundle) => bundle.TypeOfEffect == EffectType.MixtureProvider && bundle.Target == EffectTarget.Mixture;

            clip.Effects ??= new Dictionary<string, IEffect>();
            clip.EffectProviders ??= new Dictionary<Guid, IEffectProvider>();

            var allProviderFactories = EffectServices.GetAvailableEffectProviders();
            var localizedProviderNames = EffectServices.GetLocalizedEffectProviderNames(CapabilityCatalog, "", false);

            var mixtureProviderFactoryItems = allProviderFactories
                .Where(kvp => kvp.Value().Target == EffectTarget.Mixture)
                .Select(kvp => new
                {
                    TypeName = kvp.Key,
                    Factory = kvp.Value,
                    DisplayName = localizedProviderNames.GetValueOrDefault(kvp.Key, kvp.Key)
                })
                .OrderBy(x => x.DisplayName, StringComparer.Ordinal)
                .ToList();

            var mixtureProviders = clip.EffectProviders
                ?.Where(kvp => kvp.Value.Target == EffectTarget.Mixture)
                ?.Select(c => c.Value)
                ?.ToList() ?? [];

            var ppb = new PropertyPanelBuilder();

            if (mixtureProviders.Count > 1)
            {
                ppb.AddText(new Label
                {
                    Text = PPLocalizedResources.Mixture_ErrMultiplePvd,
                    TextColor = Colors.Orange
                });
            }

            var mixturePlaceholder = mixtureProviders.Count == 0 ? new ClassicOverlayMixtureProvider() : null;
            var bundle = mixtureProviders.FirstOrDefault() ?? mixturePlaceholder;
            if (bundle is not null)
            {
                var bundleId = bundle.Id;
                string localizedName = localizedProviderNames.GetValueOrDefault(bundle.TypeName, bundle.TypeName);

                ppb.AddText(new SingleLineLabel(localizedName ?? bundle.Name, 20));
                ppb.AddText(new Label
                {
                    Text = PPLocalizedResources.Mixture_UnsupportWarn,
                    TextColor = Colors.Yellow
                });
                try
                {
                    var bundlePpb = EffectServices.GetUIProvider(bundle).CreateUI(bundle);
                    ppb.AddFromAnother(bundlePpb, bundle);
                }
                catch (Exception ex)
                {
                    Log(ex, $"loading mixture bundle {bundle.TypeName}", this);
                    ppb.AddText(new Label
                    {
                        Text = $"Error loading bundle UI: {ex.Message}",
                        TextColor = Colors.Yellow
                    });
                }

                if (mixturePlaceholder is null)
                {
                    ppb.AddButton(PPLocalizedResources.EffectProp_Remove, (s, e) => RunPanelAction(() =>
                    {
                        if (clip.EffectProviders is { } providers)
                            EffectBindingHelper.RemoveProvider(providers, bundleId);
                        RebuildAllEffects(clip);
                        handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                    }));
                }
                ppb.AddSeparator();
            }
            if (mixturePlaceholder is not null)
            {
                ppb.AppendWhen(mixtureProviderFactoryItems.Count > 0, c => c.AddCustomChild(BuildAddEffectPanel(EffectTarget.Mixture, page, allProviderFactories, ppb, handler, false)));
            }

            ppb.PropertyChanged += GuardPanelChange((s, e) =>
            {
                if (s is IEffectProvider senderProvider)
                {
                    bool materializing = ReferenceEquals(senderProvider, mixturePlaceholder)
                        && !clip.EffectProviders.ContainsKey(senderProvider.Id);
                    if (materializing && Equals(e.Value, e.OriginValue)) return;
                    if (materializing && !TryMaterializeMixturePlaceholder(clip, senderProvider))
                    {
                        handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                        return;
                    }
                    if (clip.EffectProviders.TryGetValue(senderProvider.Id, out var editingProvider))
                    {
                        var fieldUpdate = EffectServices.GetUIProvider(senderProvider).HandlePropertyPanelChange(senderProvider, e);
                        var updated = fieldUpdate.newParams;
                        if (fieldUpdate.newFields is not null)
                        {
                            editingProvider.Fields = fieldUpdate.newFields;
                        }
                        else if (updated is { Count: > 0 })
                        {
                            var fields = new Dictionary<string, IEffectArgumentField>();
                            foreach (var kvp in updated)
                            {
                                fields[kvp.Key] = new StaticEffectArgumentField(kvp.Value, EffectArgumentFieldType.Unknown);
                            }
                            editingProvider.Fields = fields;
                        }
                        RebuildAllEffects(clip);
                        handler?.Invoke(s, materializing
                            ? new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null) : e);
                    }
                    return;
                }
                else if (e.Id == "AddProvider")
                {
                    int currentCount = clip.EffectProviders.Values.Count(IsMixtureProvider);
                    if (currentCount >= 1)
                    {
                        page.Dispatcher.Dispatch(async () => await RunPanelActionAsync(async () =>
                        {
                            await page.DisplayAlertAsync(Localized._Info, PPLocalizedResources.Mixture_ErrSingle, Localized._OK);
                        }));
                        return;
                    }
                    if (ppb.Properties.TryGetValue("NewProviderType", out var typeObj) && typeObj is string bundleTypeName)
                    {
                        if (allProviderFactories.TryGetValue(bundleTypeName, out var factory))
                        {
                            var instance = factory();
                            if (!CanSelectEffectProvider(instance, EffectTarget.Mixture))
                            {
                                Log($"Rejected mixture provider {bundleTypeName} for clip {clip.Id}.", "warning");
                                return;
                            }
                            instance.Id = Guid.NewGuid();
                            instance.DisconnectMainInput();
                            instance.SetFinalOutputSource(false);
                            clip.EffectProviders ??= new Dictionary<Guid, IEffectProvider>();
                            clip.EffectProviders[instance.Id] = instance;
                            EffectBindingHelper.AutoConnectProviderToOutput(clip.EffectProviders, instance, clip.GetEffectTarget());

                            RebuildAllEffects(clip);
                            handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                        }
                    }
                }

                handler?.Invoke(s, e);
            });

            return ppb.BuildWithScrollView();
        }

        #endregion

        #region effect misc

        internal sealed class EffectProviderCardItem
        {
            public required string ProviderTypeName { get; init; }
            public required string Title { get; init; }
            public required string Description { get; init; }
            public ImageSource? Thumbnail { get; init; }
            public MediaSource? VideoThumbnail { get; init; }
            public required string EffectTypeName { get; init; }
        }

        private sealed class EffectProviderCardLayout(double cardWidth, double cardHeight) : Microsoft.Maui.Controls.Layout
        {
            protected override ILayoutManager CreateLayoutManager() => new CardLayoutManager(this, cardWidth, cardHeight);

            private sealed class CardLayoutManager(EffectProviderCardLayout layout, double cardWidth, double cardHeight) : LayoutManager(layout)
            {
                private int columns = 1;

                public override Size Measure(double widthConstraint, double heightConstraint)
                {
                    double width = double.IsFinite(widthConstraint) ? Math.Max(0, widthConstraint) : Layout.Count * cardWidth;
                    columns = (int)Math.Max(1, Math.Min(Layout.Count, Math.Floor(width / cardWidth)));
                    foreach (var child in Layout)
                        child.Measure(Math.Min(cardWidth, width), cardHeight);

                    // Arrangement reuses these columns so fractional width rounding cannot change the row count.
                    return new Size(
                        ResolveConstraints(widthConstraint, Layout.Width, width, Layout.MinimumWidth, Layout.MaximumWidth),
                        ResolveConstraints(heightConstraint, Layout.Height, (Layout.Count + columns - 1) / columns * cardHeight,
                            Layout.MinimumHeight, Layout.MaximumHeight));
                }

                public override Size ArrangeChildren(Rect bounds)
                {
                    for (int i = 0; i < Layout.Count; i++)
                        Layout[i].Arrange(new Rect(bounds.X + i % columns * cardWidth, bounds.Y + i / columns * cardHeight,
                            Math.Min(cardWidth, Math.Max(0, bounds.Width)), cardHeight));
                    return bounds.Size;
                }
            }
        }

        private static string GetEffectTypeName(EffectTarget target)
        {
            if (target.HasFlag(EffectTarget.Pipeline)) return Localized.EffectType_Pipeline;
            StringBuilder result = new();
            if (target.HasFlag(EffectTarget.Video)) result.Append(Localized.EffectType_Video);
            if (target.HasFlag(EffectTarget.Audio)) result.Append(Localized.EffectType_Audio);
            if (target.HasFlag(EffectTarget.SpeedVariance)) result.Append(Localized.EffectType_SpeedVariance);
            if (target.HasFlag(EffectTarget.Mixture)) result.Append(Localized.EffectType_Mixture);
            if (target.HasFlag(EffectTarget.ColorAdjustment)) result.Append(Localized.EffectType_ColorAdjustment);
            if (target.HasFlag(EffectTarget.ClipPosition)) result.Append(Localized.EffectType_ClipPosition);
            if (target.HasFlag(EffectTarget.Text)) result.Append(PPLocalizedResources.Effect_TextEffect);
            if (target.HasFlag(EffectTarget.VectorComponent)) result.Append(Localized.Effect_VectorComponentEffect);
            if (target.HasFlag(EffectTarget.VectorPicture)) result.Append(Localized.Effect_VectorPictureEffect);
            if (target.HasFlag(EffectTarget.IsKeyFramed)) result.Append(Localized.EffectType_KeyFramed);
            return result.ToString();
        }

        internal static string GetEffectTypeName(IEffectProvider provider) => provider switch
        {
            VirtualAudioSourceProvider => Localized.DraftPage_AssetPanel_AssetType_VirtualAudio,
            VirtualVideoSourceProvider => Localized.DraftPage_AssetPanel_AssetType_VirtualVideo,
            _ => GetEffectTypeName(provider.Target),
        };

        internal static bool CanSelectEffectProvider(
            IEffectProvider provider,
            EffectTarget target,
            bool ignoreIsNotVisibleInNewEffectSelector = false,
            bool hideKeyFramedProviders = false,
            bool includePipelineProviders = false)
        {
            const EffectTarget targetKinds = EffectTarget.Video | EffectTarget.Audio | EffectTarget.Text
                | EffectTarget.VectorComponent | EffectTarget.VectorPicture | EffectTarget.SpeedVariance | EffectTarget.Mixture
                | EffectTarget.ColorAdjustment | EffectTarget.SourceReplacement | EffectTarget.ValueProvider | EffectTarget.ClipPosition
                | EffectTarget.AudioMixture;
            bool pipeline = provider.Target.HasFlag(EffectTarget.Pipeline);
            if (provider.TypeOfEffect == EffectType.Transform || pipeline && !includePipelineProviders)
                return false;
            if (!pipeline && target != EffectTarget.NotSpecified && (provider.Target & target & targetKinds) == 0)
                return false;
            if (!pipeline && target != EffectTarget.NotSpecified && target.HasFlag(EffectTarget.Text)
                && provider.Target.HasFlag(EffectTarget.SourceReplacement))
                return false;
            bool keyFramed = provider.Target.HasFlag(EffectTarget.IsKeyFramed) || provider is IKeyFramedEffectProvider;
            if (target != EffectTarget.NotSpecified && target.HasFlag(EffectTarget.IsKeyFramed) && !keyFramed)
                return false;
            return (!hideKeyFramedProviders || !keyFramed)
                && (ignoreIsNotVisibleInNewEffectSelector || !provider.Target.HasFlag(EffectTarget.IsNotVisibleInNewEffectSelector));
        }

        public static View BuildAddEffectPanel(
            EffectTarget target,
            Page page,
           Dictionary<string, Func<IEffectProvider>> bundlesFactories,
            PropertyPanelBuilder ppb,
            EventHandler<PropertyPanelPropertyChangedEventArgs> handler,
            bool showSubfix = true,
            bool ignoreIsNotVisibleInNewEffectSelector = false,
            bool hideKeyFramedProviders = false,
            bool includePipelineProviders = false)
        {
            View EmptyPanel()
            {
                return new Border
                {
                    StrokeShape = new RoundRectangle { CornerRadius = 12 },
                    Stroke = new SolidColorBrush(Colors.Gray.WithAlpha(0.25f)),
                    Background = new SolidColorBrush(Colors.Transparent),
                    Padding = 12,
                    Content = new Label
                    {
                        Text = PPLocalizedResources.Add_Effect_None,
                        Opacity = 0.7,
                        FontSize = 13
                    }
                };
            }

            if (bundlesFactories == null || bundlesFactories.Count == 0) return EmptyPanel();


            void AddProvider(string bundleTypeName)
            {
                if (!bundlesFactories.TryGetValue(bundleTypeName, out var factory)
                    || !CanSelectEffectProvider(factory(), target, ignoreIsNotVisibleInNewEffectSelector, hideKeyFramedProviders, includePipelineProviders))
                {
                    Log($"Rejected effect provider {bundleTypeName} for target {target}.", "warning");
                    return;
                }
                ppb.Properties["NewProviderType"] = bundleTypeName;
                PropertyPanelPropertyChangedEventArgs.CreateAndInvoke(ppb, "AddProvider", bundleTypeName);
                handler?.Invoke(ppb, new PropertyPanelPropertyChangedEventArgs("AddProvider", bundleTypeName, bundleTypeName));
            }

            var cards = new List<EffectProviderCardItem>();
            var localizedNames = EffectServices.GetLocalizedEffectProviderNames(Environment.NewLine, showSubfix);
            foreach (var kvp in bundlesFactories.OrderBy(k => k.Key))
            {
                var bundleTypeName = kvp.Key;
                IEffectProvider instance;
                try
                {
                    instance = kvp.Value();
                }
                catch (Exception ex)
                {
                    Log(ex, $"Create effect provider {bundleTypeName} for selector", typeof(ClipInfoBuilder));
                    continue;
                }
                if (!CanSelectEffectProvider(instance, target, ignoreIsNotVisibleInNewEffectSelector, hideKeyFramedProviders, includePipelineProviders))
                    continue;
                try
                {
                    var uiProvider = EffectServices.GetUIProvider(instance);
                    var displayItem = uiProvider.GetDisplayItem(instance);
                    var description = uiProvider.GetLocalizedEffectDescription(instance, PluginManager.CurrentLocale);

                    cards.Add(new EffectProviderCardItem
                    {
                        ProviderTypeName = bundleTypeName,
                        Title = localizedNames.GetValueOrDefault(bundleTypeName, bundleTypeName),
                        Description = description,
                        Thumbnail = displayItem.Thumbnail,
                        VideoThumbnail = displayItem.VideoThumbnail,
                        EffectTypeName = GetEffectTypeName(instance),
                    });
                }
                catch
                {
                    cards.Add(new EffectProviderCardItem
                    {
                        ProviderTypeName = bundleTypeName,
                        Title = bundleTypeName,
                        Description = "",
                        Thumbnail = null,
                        EffectTypeName = GetEffectTypeName(instance)
                    });
                }
            }

            if (cards.Count == 0) return EmptyPanel();

            return BuildProviderPickerPanel(cards, page,
                typeName => ppb.Properties["NewProviderType"] = typeName, AddProvider);
        }

        internal static View BuildProviderPickerPanel(
            List<EffectProviderCardItem> cards, Page page, Action<string>? onSelected, Action<string> onAdd,
            string? selectionText = null, string? addText = null, string? emptyText = null,
            Func<EffectProviderCardItem, CancellationToken, Task<MediaSource?>>? loadPreview = null,
            bool horizontal = false, double cardWidth = 210, double cardHeight = 160,
            string? initialSelectedTypeName = null, bool showHeader = true)
        {
            double cardMargin = horizontal ? 4 : 6;

            // ─── Collect unique categories for filter ───
            var allCategories = cards
                .Select(c => c.EffectTypeName)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct()
                .OrderBy(c => c)
                .ToList();

            Microsoft.Maui.Controls.Layout cardLayout = horizontal
                ? new HorizontalStackLayout { Spacing = 0 }
                : new EffectProviderCardLayout(cardWidth + cardMargin * 2, cardHeight + cardMargin * 2);
            ScrollView? horizontalScroll = horizontal
                ? new ScrollView
                {
                    Orientation = ScrollOrientation.Horizontal,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Default,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Never,
                    Content = cardLayout,
                }
                : null;
            View cardsContainer = horizontalScroll ?? (View)cardLayout;
            var emptyLabel = new Label
            {
                Text = emptyText ?? PPLocalizedResources.Add_Effect_None,
                FontSize = horizontal ? 14 : 18,
                IsVisible = cards.Count == 0
            };
            cardsContainer.IsVisible = cards.Count > 0;

#if WINDOWS
            var configuredScrollViewers = new Dictionary<Microsoft.UI.Xaml.Controls.ScrollViewer, bool>();
            var scrollViewerHandlers = new Dictionary<Microsoft.UI.Xaml.Controls.ScrollViewer, Windows.Foundation.TypedEventHandler<Microsoft.UI.Xaml.UIElement, Microsoft.UI.Xaml.Input.GettingFocusEventArgs>>();
            bool pointerInCardLayout = false;
            Microsoft.UI.Xaml.Input.PointerEventHandler cardPointerEntered = (_, _) => pointerInCardLayout = true;
            Microsoft.UI.Xaml.Input.PointerEventHandler cardPointerExited = (_, _) => pointerInCardLayout = false;
            Microsoft.UI.Xaml.FrameworkElement? hookedCardLayoutElement = null;

            static bool IsDescendantOf(Microsoft.UI.Xaml.DependencyObject? candidate, Microsoft.UI.Xaml.DependencyObject? ancestor)
            {
                if (candidate is null || ancestor is null) return false;
                for (var cur = candidate; cur is not null; cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur))
                    if (ReferenceEquals(cur, ancestor)) return true;
                return false;
            }

            static bool IsOutsideScrollViewerViewport(Microsoft.UI.Xaml.Controls.ScrollViewer sv, Microsoft.UI.Xaml.FrameworkElement target)
            {
                if (sv.ActualWidth <= 0 || sv.ActualHeight <= 0) return false;
                var bounds = target.TransformToVisual(sv)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, target.ActualWidth, target.ActualHeight));
                return bounds.Bottom <= 0
                    || bounds.Top >= sv.ActualHeight
                    || bounds.Right <= 0
                    || bounds.Left >= sv.ActualWidth;
            }

            void ConfigureAncestorScrollViewers() => RunPanelAction(() =>
            {
                var currentCardLayoutElement = cardLayout.Handler?.PlatformView as Microsoft.UI.Xaml.FrameworkElement;
                if (!ReferenceEquals(hookedCardLayoutElement, currentCardLayoutElement))
                {
                    if (hookedCardLayoutElement is not null)
                    {
                        hookedCardLayoutElement.PointerEntered -= cardPointerEntered;
                        hookedCardLayoutElement.PointerExited -= cardPointerExited;
                    }
                    hookedCardLayoutElement = currentCardLayoutElement;
                    pointerInCardLayout = false;
                    if (hookedCardLayoutElement is not null)
                    {
                        hookedCardLayoutElement.PointerEntered += cardPointerEntered;
                        hookedCardLayoutElement.PointerExited += cardPointerExited;
                    }
                }

                void ApplyScrollViewerFocusBehavior(Microsoft.UI.Xaml.Controls.ScrollViewer sv)
                {
                    sv.BringIntoViewOnFocusChange = false;
                    if (configuredScrollViewers.TryAdd(sv, sv.IsTabStop))
                    {
                        Windows.Foundation.TypedEventHandler<Microsoft.UI.Xaml.UIElement, Microsoft.UI.Xaml.Input.GettingFocusEventArgs> onGettingFocus = (_, args) =>
                        {
                            // Clicking a non-focusable card on Windows can move FocusState.Pointer to the first
                            // focusable descendant (e.g. SearchBar at the top) or an offscreen control, which
                            // scrolls the ScrollViewer back to the top even when BringIntoViewOnFocusChange is false.
                            if (args.FocusState != Microsoft.UI.Xaml.FocusState.Pointer) return;
                            if (args.NewFocusedElement is not Microsoft.UI.Xaml.FrameworkElement target) return;
                            if (IsDescendantOf(target, hookedCardLayoutElement)) return;
                            if (IsOutsideScrollViewerViewport(sv, target) || pointerInCardLayout)
                                args.TryCancel();
                        };
                        sv.GettingFocus += onGettingFocus;
                        scrollViewerHandlers[sv] = onGettingFocus;
                    }
                    sv.IsTabStop = false;
                }

                for (Element? e = cardLayout.Parent; e is not null; e = e.Parent)
                {
                    if (e is ScrollView scroll && scroll.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.ScrollViewer sv)
                        ApplyScrollViewerFocusBehavior(sv);
                }

                if (currentCardLayoutElement is not null)
                {
                    for (var cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(currentCardLayoutElement);
                         cur is not null;
                         cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur))
                    {
                        if (cur is Microsoft.UI.Xaml.Controls.ScrollViewer sv)
                            ApplyScrollViewerFocusBehavior(sv);
                    }
                }
            }, page);
            cardLayout.Loaded += (_, _) => ConfigureAncestorScrollViewers();
            cardLayout.HandlerChanged += (_, _) => ConfigureAncestorScrollViewers();
            cardLayout.Unloaded += (_, _) => RunPanelAction(() =>
            {
                if (hookedCardLayoutElement is not null)
                {
                    hookedCardLayoutElement.PointerEntered -= cardPointerEntered;
                    hookedCardLayoutElement.PointerExited -= cardPointerExited;
                    hookedCardLayoutElement = null;
                }
                pointerInCardLayout = false;
                foreach (var (sv, originalIsTabStop) in configuredScrollViewers)
                {
                    sv.IsTabStop = originalIsTabStop;
                    if (scrollViewerHandlers.TryGetValue(sv, out var handler))
                        sv.GettingFocus -= handler;
                }
                configuredScrollViewers.Clear();
                scrollViewerHandlers.Clear();
            }, page);
            if (horizontalScroll is not null)
            {
                Microsoft.UI.Xaml.Input.PointerEventHandler wheelHandler = (_, args) =>
                {
                    if (horizontalScroll.Handler?.PlatformView is not Microsoft.UI.Xaml.Controls.ScrollViewer sv) return;
                    var delta = args.GetCurrentPoint(sv).Properties.MouseWheelDelta;
                    if (delta == 0 || sv.ScrollableWidth <= 0) return;
                    double target = Math.Clamp(sv.HorizontalOffset - delta * 0.85, 0, sv.ScrollableWidth);
                    sv.ChangeView(target, null, null, disableAnimation: true);
                    args.Handled = true;
                };
                horizontalScroll.Loaded += (_, _) =>
                {
                    if (horizontalScroll.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.ScrollViewer sv)
                        sv.PointerWheelChanged += wheelHandler;
                };
                horizontalScroll.Unloaded += (_, _) =>
                {
                    if (horizontalScroll.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.ScrollViewer sv)
                        sv.PointerWheelChanged -= wheelHandler;
                };
            }
#endif

            // Filter state
            string? filterSearchText = null;
            string? filterCategory = null;
            string? selectedTypeName = initialSelectedTypeName;
            Border? selectedCard = null;

            void ApplyCardSelectionStyle(Border border, bool isSelected)
            {
                border.Stroke = new SolidColorBrush(isSelected ? Colors.DodgerBlue : Colors.Gray.WithAlpha(0.25f));
                border.Background = new SolidColorBrush(isSelected ? Colors.DodgerBlue.WithAlpha(0.1f) : Colors.Transparent);
            }

            void ApplyFilter()
            {
                IEnumerable<EffectProviderCardItem> filtered = cards;

                if (!string.IsNullOrWhiteSpace(filterSearchText))
                {
                    var lower = filterSearchText.ToLowerInvariant();
                    filtered = filtered.Where(c =>
                        c.Title.Contains(lower, StringComparison.OrdinalIgnoreCase) ||
                        c.Description.Contains(lower, StringComparison.OrdinalIgnoreCase) ||
                        c.ProviderTypeName.Contains(lower, StringComparison.OrdinalIgnoreCase));
                }

                if (!string.IsNullOrWhiteSpace(filterCategory))
                {
                    filtered = filtered.Where(c => c.EffectTypeName == filterCategory);
                }

                selectedCard = null;
                var items = filtered.ToList();
                emptyLabel.IsVisible = items.Count == 0;
                cardsContainer.IsVisible = items.Count > 0;
                BindableLayout.SetItemsSource(cardLayout, items);
            }

            // ─── Search bar ───
            var searchBar = new SearchBar
            {
                Placeholder = PPLocalizedResources.Effect_Add_Search
            };
            searchBar.TextChanged += (_, e) => RunPanelAction(() =>
            {
                filterSearchText = e.NewTextValue;
                ApplyFilter();
            }, page);

            // ─── Category filter picker ───
            var categoryPicker = new Picker
            {
                WidthRequest = 130
            };
            categoryPicker.Items.Add(PPLocalizedResources.Effect_Add_Search_Any);
            foreach (var cat in allCategories)
            {
                categoryPicker.Items.Add(cat);
            }
            categoryPicker.SelectedIndexChanged += (_, _) => RunPanelAction(() =>
            {
                filterCategory = categoryPicker.SelectedIndex <= 0 ? null : categoryPicker.Items[categoryPicker.SelectedIndex];
                ApplyFilter();
            }, page);

            // ─── Filter bar ───
            var filterBar = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto)
                },
                Margin = new Thickness(0, 0, 0, horizontal ? 2 : 8)
            };
            filterBar.Add(new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                Margin = new Thickness(0, 0, 8, 0),
                Content = searchBar
            }, 0, 0);
            filterBar.Add(categoryPicker, 1, 0);

            BindableLayout.SetItemsSource(cardLayout, cards);
            BindableLayout.SetItemTemplate(cardLayout, new DataTemplate(() =>
            {
                // ─── Preview image ───
                var image = new Image
                {
                    Aspect = Aspect.AspectFill,
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Fill
                };
                image.SetBinding(Image.SourceProperty, nameof(EffectProviderCardItem.Thumbnail));

                // ─── Video preview (hidden by default) ───
                var mediaPlayer = new MediaElement
                {
                    Aspect = loadPreview is null ? Aspect.AspectFill : Aspect.AspectFit,
                    ShouldAutoPlay = true,
                    ShouldLoopPlayback = true,
                    ShouldMute = true,
                    ShouldShowPlaybackControls = false,
                    IsVisible = false,
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Fill
                };

                // ─── Effect type label (bottom-left overlay on thumbnail) ───
                var typeLabel = new Label
                {
                    FontSize = 10,
                    TextColor = Colors.White,
                    VerticalOptions = LayoutOptions.End,
                    HorizontalOptions = LayoutOptions.Start,
                    Padding = new Thickness(4, 2),
                    Background = new SolidColorBrush(Colors.Black.WithAlpha(0.5f)),
                    LineBreakMode = LineBreakMode.TailTruncation,
                    MaxLines = 1,
                };
                typeLabel.SetBinding(Label.TextProperty, nameof(EffectProviderCardItem.EffectTypeName));

                // ─── Effect name label (bottom-right overlay on thumbnail) ───
                var nameLabel = new Label
                {
                    FontSize = 10,
                    TextColor = Colors.White,
                    VerticalOptions = LayoutOptions.End,
                    HorizontalOptions = LayoutOptions.End,
                    HorizontalTextAlignment = TextAlignment.End,
                    Padding = new Thickness(4, 2),
                    Background = new SolidColorBrush(Colors.Black.WithAlpha(0.5f)),
                    LineBreakMode = LineBreakMode.TailTruncation,
                    MaxLines = 2,
                };
                nameLabel.SetBinding(Label.TextProperty, nameof(EffectProviderCardItem.Title));

                var bottomLabelsGrid = new Grid
                {
                    ColumnDefinitions =
                    {
                        new ColumnDefinition(GridLength.Auto),
                        new ColumnDefinition(GridLength.Star),
                    },
                    ColumnSpacing = 4,
                    VerticalOptions = LayoutOptions.End,
                    Margin = new Thickness(6, 0, 6, 6),
                };
                bottomLabelsGrid.Add(typeLabel, 0, 0);
                bottomLabelsGrid.Add(nameLabel, 1, 0);

                // ─── Preview area (fills card) ───
                var previewGrid = new Grid
                {
                    Children = { image, mediaPlayer, bottomLabelsGrid }
                };

                // ─── Hover overlay (hidden by default, slides up from bottom) ───
                var hoverTitle = new Label
                {
                    FontSize = 13,
                    FontAttributes = FontAttributes.Bold,
                    TextColor = Colors.White,
                    LineBreakMode = LineBreakMode.TailTruncation,
                    MaxLines = 2
                };
                hoverTitle.SetBinding(Label.TextProperty, nameof(EffectProviderCardItem.Title));

                var hoverDesc = new Label
                {
                    FontSize = 11,
                    TextColor = Colors.White.WithAlpha(0.85f),
                    LineBreakMode = LineBreakMode.TailTruncation,
                    MaxLines = 2
                };
                hoverDesc.SetBinding(Label.TextProperty, nameof(EffectProviderCardItem.Description));

                var hoverOverlay = new Border
                {
                    IsVisible = false,
                    VerticalOptions = LayoutOptions.End,
                    Background = new SolidColorBrush(Colors.Gray.WithAlpha(0.85f)),
                    Padding = new Thickness(8, 6),
                    StrokeThickness = 0,
                    Content = new VerticalStackLayout
                    {
                        Spacing = 2,
                        Children = { hoverTitle, hoverDesc }
                    }
                };

                // ─── Main card container ───
                var cardContent = new Grid
                {
                    Children = { previewGrid, hoverOverlay }
                };

                var border = new Border
                {
                    Padding = 0,
                    StrokeShape = new RoundRectangle { CornerRadius = 12 },
                    Stroke = new SolidColorBrush(Colors.Gray.WithAlpha(0.25f)),
                    StrokeThickness = 2,
                    Background = new SolidColorBrush(Colors.Transparent),
                    Content = cardContent
                };
                var card = new Grid
                {
                    Padding = new Thickness(cardMargin),
                    WidthRequest = horizontal ? cardWidth + cardMargin * 2 : -1,
                    HeightRequest = horizontal ? cardHeight + cardMargin * 2 : -1,
                    Children = { border }
                };
                bool hovered = false, loaded = false;
                var visibilityParents = new List<VisualElement>();
                CancellationTokenSource? previewCts = null;
                var loading = new ActivityIndicator
                {
                    IsVisible = false,
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center
                };
                async Task ShowPreview()
                {
                    if (loadPreview is null || !loaded || border.BindingContext is not EffectProviderCardItem item) return;
                    previewCts?.Cancel();
                    var cts = new CancellationTokenSource();
                    previewCts = cts;
                    loading.IsRunning = loading.IsVisible = true;
                    try
                    {
                        var source = await loadPreview(item, cts.Token);
                        if (cts.IsCancellationRequested || !loaded || !hovered ||
                            !ReferenceEquals(border.BindingContext, item) || source is null) return;
                        mediaPlayer.Source = source;
                        mediaPlayer.IsVisible = true;
                        image.IsVisible = false;
                        mediaPlayer.Play();
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        Log(ex, $"Load provider preview {item.ProviderTypeName}", typeof(ClipInfoBuilder));
                    }
                    finally
                    {
                        if (ReferenceEquals(previewCts, cts))
                        {
                            previewCts = null;
                            loading.IsRunning = loading.IsVisible = false;
                        }
                        cts.Dispose();
                    }
                }
                void StopPreview()
                {
                    previewCts?.Cancel();
                    loading.IsRunning = loading.IsVisible = false;
                    try
                    {
                        if (mediaPlayer.Source is not null) mediaPlayer.Stop();
                        mediaPlayer.Source = null;
                    }
                    catch (Exception ex)
                    {
                        Log(ex, "Stop provider preview", typeof(ClipInfoBuilder));
                    }
                    mediaPlayer.IsVisible = false;
                    image.IsVisible = true;
                }

                bool IsCardVisible()
                {
                    if (card.Width <= 0 || card.Height <= 0) return false;
                    var bounds = new Rect(0, 0, card.Width, card.Height);
                    for (Element? e = card; e is not null; e = e.Parent)
                    {
                        if (e is not VisualElement v) continue;
                        if (!v.IsVisible || v.Opacity <= 0 || v.Width <= 0 || v.Height <= 0) return false;
                        if (v is ScrollView scroll)
                        {
                            bounds.X -= scroll.ScrollX;
                            bounds.Y -= scroll.ScrollY;
                        }
                        double left = Math.Max(0, bounds.Left), top = Math.Max(0, bounds.Top);
                        double right = Math.Min(v.Width, bounds.Right), bottom = Math.Min(v.Height, bounds.Bottom);
                        if (right <= left || bottom <= top) return false;
                        bounds = new Rect(left, top, right - left, bottom - top);
                        bounds.X += v.X + v.TranslationX;
                        bounds.Y += v.Y + v.TranslationY;
                    }
                    return true;
                }

                void UpdateVideoPreview(object? sender = null, EventArgs? args = null) => RunPanelAction(() =>
                {
                    if (border.BindingContext is not EffectProviderCardItem item || item.VideoThumbnail is null) return;
                    if (!loaded || !IsCardVisible())
                    {
                        if (mediaPlayer.Source is not null) StopPreview();
                        return;
                    }
                    if (ReferenceEquals(mediaPlayer.Source, item.VideoThumbnail)) return;
                    try
                    {
                        mediaPlayer.IsVisible = true;
                        image.IsVisible = false;
                        mediaPlayer.Source = item.VideoThumbnail;
                        mediaPlayer.Play();
                    }
                    catch (Exception ex)
                    {
                        Log(ex, $"Play provider preview {item.ProviderTypeName}", typeof(ClipInfoBuilder));
                        StopPreview();
                    }
                }, page);

                void OnPreviewLayoutChanged(object? sender, PropertyChangedEventArgs args) => RunPanelAction(() =>
                {
                    if (args.PropertyName is "IsVisible" or "Opacity" or "Bounds" or "X" or "Y" or "Width" or "Height" or "TranslationX" or "TranslationY")
                        UpdateVideoPreview();
                }, page);

                if (loadPreview is not null) previewGrid.Children.Add(loading);
                card.Loaded += (_, _) => RunPanelAction(() =>
                {
                    if (loaded) return;
                    loaded = true;
                    for (Element? e = card; e is not null; e = e.Parent)
                    {
                        if (e is not VisualElement v) continue;
                        visibilityParents.Add(v);
                        v.PropertyChanged += OnPreviewLayoutChanged;
                        if (v is ScrollView scroll) scroll.Scrolled += UpdateVideoPreview;
                    }
                    UpdateVideoPreview();
                }, page);
                border.BindingContextChanged += async (_, _) => await RunPanelActionAsync(async () =>
                {
                    StopPreview();
                    bool isSelected = border.BindingContext is EffectProviderCardItem ctx
                        && string.Equals(ctx.ProviderTypeName, selectedTypeName, StringComparison.Ordinal);
                    ApplyCardSelectionStyle(border, isSelected);
                    if (isSelected) selectedCard = border;
                    else if (ReferenceEquals(selectedCard, border)) selectedCard = null;
                    UpdateVideoPreview();
                    if (loaded && hovered && border.BindingContext is EffectProviderCardItem { VideoThumbnail: null })
                        await ShowPreview();
                }, page);
                card.Unloaded += (_, _) => RunPanelAction(() =>
                {
                    loaded = false;
                    hovered = false;
                    foreach (var v in visibilityParents)
                    {
                        v.PropertyChanged -= OnPreviewLayoutChanged;
                        if (v is ScrollView scroll) scroll.Scrolled -= UpdateVideoPreview;
                    }
                    visibilityParents.Clear();
                    hoverOverlay.IsVisible = false;
                    StopPreview();
                }, page);

                // ─── Hover handling ───
                async void OnHover(bool isHovered) => await RunPanelActionAsync(async () =>
                {
                    hovered = isHovered;
                    hoverOverlay.IsVisible = isHovered;
                    if (loadPreview is null || border.BindingContext is not EffectProviderCardItem { VideoThumbnail: null }) return;
                    if (isHovered) await ShowPreview();
                    else StopPreview();
                }, page);

#if MACCATALYST || WINDOWS
                var pointerGesture = new PointerGestureRecognizer();
                pointerGesture.PointerEntered += (_, _) => OnHover(true);
                pointerGesture.PointerExited += (_, _) => OnHover(false);
                cardContent.GestureRecognizers.Add(pointerGesture);
#endif

                void SelectCard(Border selected)
                {
                    if (selectedCard == selected) return;
                    if (selectedCard is { } previous)
                        ApplyCardSelectionStyle(previous, false);
                    ApplyCardSelectionStyle(selected, true);
                    selectedCard = selected;
                    if (selected.BindingContext is EffectProviderCardItem ctx)
                        selectedTypeName = ctx.ProviderTypeName;
                }

                UIServices.RegisterSelectOrContextMenu(
                    border,
                    OnSelected: () => RunPanelAction(() =>
                    {
                        if (border.BindingContext is EffectProviderCardItem item)
                        {
                            SelectCard(border);
                            onSelected?.Invoke(item.ProviderTypeName);
                            Log($"Selected effect provider {item.ProviderTypeName}.", "debug");
                        }
                    }, page),
                    OnClicked: () => RunPanelAction(() =>
                    {
                        if (border.BindingContext is EffectProviderCardItem item)
                        {
                            SelectCard(border);
                            onAdd(item.ProviderTypeName);
                        }
                    }, page),
                    OnContextMenuClick: async () => await RunPanelActionAsync(async () =>
                    {
                        if (border.BindingContext is not EffectProviderCardItem item) return;
                        var verbs = new[] { addText ?? PPLocalizedResources.Add_Effect, Localized.AssetPage_ShowPreview };
                        int action = Array.IndexOf(verbs, await page.DisplayActionSheetAsync(item.Title, Localized._Cancel, null, verbs));
                        switch (action)
                        {
                            case 0:
                                onAdd(item.ProviderTypeName);
                                break;
                            case 1:
                                await page.DisplayAlertAsync(Localized._Info, item.Description, Localized._OK);
                                break;
                        }
                    }, page)
                );

                return card;
            }));

            var root = new VerticalStackLayout { Spacing = horizontal ? 4 : 6 };
            if (showHeader)
            {
                root.Children.Add(new Label
                {
                    Text = selectionText ?? PPLocalizedResources.Add_Effect_Select,
                    Opacity = 0.7,
                    FontSize = 13
                });
            }
            root.Children.Add(filterBar);
            root.Children.Add(cardsContainer);
            root.Children.Add(emptyLabel);
            return root;
        }

        public View BuildClassicEffectTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            PropertyPanelBuilder ppb = new();
            ppb.AddText(new Label { Text = PPLocalizedResources.EffectProp_ClassicEffectPageWarn, TextColor = Colors.Yellow });

            var localizedEffectDisplayName = EffectServices.GetLocalizedEffectNames();

            if (clip.Effects != null)
            {
                foreach (var effectKvp in clip.Effects.OrderBy(c => c.Value.Index))
                {
                    var effectKey = effectKvp.Key;
                    var effect = effectKvp.Value;
                    var effectProviderInstance = EffectHelper.EffectsProviderEnum.TryGetValue(effect.TypeName, out var providerFactory) ? providerFactory() : null;
                    ppb.AddText(new TitleAndDescriptionLineLabel(effect.Name, localizedEffectDisplayName.TryGetValue(effect.TypeName, out var disp) ? disp : effect.TypeName));
                    ppb.AddCheckbox($"Effect|{effectKey}|Enabled", PPLocalizedResources._Enabled, effect.Enabled);
                    ppb.AddEntry($"Effect|{effectKey}|Index", PPLocalizedResources.EffectProp_Index, effect.Index.ToString(), "-1");
                    foreach (var paramName in effectProviderInstance?.ParametersNeeded ?? new List<string>())
                    {
                        if (effectProviderInstance is null || !effectProviderInstance.ParametersType.TryGetValue(paramName, out var paramType)) continue;

                        var currentVal = effect.Parameters.ContainsKey(paramName) ? effect.Parameters[paramName] : null;

                        if (currentVal is JsonElement je)
                        {
                            if (je.ValueKind == JsonValueKind.True || je.ValueKind == JsonValueKind.False)
                                currentVal = je.GetBoolean();
                            else if (je.ValueKind == JsonValueKind.String)
                                currentVal = je.GetString();
                            else
                                currentVal = je.ToString();
                        }

                        string controlId = $"Effect|{effectKey}|{paramName}";

                        if (paramType == "bool")
                        {
                            bool val = false;
                            if (currentVal is bool b) val = b;
                            else if (bool.TryParse(currentVal?.ToString(), out var bParsed)) val = bParsed;
                            ppb.AddCheckbox(controlId, PluginManager.GetLocalizationItem($"_{paramName}", paramName), val);
                        }
                        else
                        {
                            string valStr = currentVal?.ToString() ?? "";
                            ppb.AddEntry(controlId, PluginManager.GetLocalizationItem($"_{paramName}", paramName), valStr, "");
                        }
                    }
                    ppb.AddSeparator();
                    IEffectProvider? eb = null;
                    ppb.AddCustomChild("IEffect.ID", new Label { Text = effect.Id });
                    ppb.AddCustomChild("IEffect.TypeName", new Label { Text = effect.TypeName });
                    ppb.AddCustomChild("IEffect.TypeOfEffect", new Label { Text = effect.TypeOfEffect.ToString() });
                    ppb.AddCustomChild("IEffect.ImplementType", new Label { Text = effect.ImplementType.ToString() });
                    ppb.AddCustomChild("IEffect.IsDeterministic", new Label { Text = effect.IsDeterministic.ToString() });
                    ppb.AppendWhen(
                       condition: (Guid.TryParse(effect.BindedEffectProvidingSystemID, out var g) && (clip.EffectProviders?.TryGetValue(g, out eb) ?? false) && eb is not null),
                       onTrue: c => c.AddCustomChild("Binded IEffectProvider", new Label { Text = $"{eb?.Name ?? "unknown"} ({effect.BindedEffectProvidingSystemID})" })
                                     .AddCustomChild("IEffectProvider.EffectTarget", new Label { Text = eb?.Target is not null ? eb.Target.ToString() : "No bundle" })
                                     .AddCustomChild("IEffectProvider.Stage", new Label { Text = eb?.Stage is not null && Enum.IsDefined(eb.Stage) ? eb.Stage.ToString() : "unknown stage" }),
                       onFalse: c => c.AddCustomChild("Binded IEffectProvider", new Label { Text = $"Unknown bundle '{effect.BindedEffectProvidingSystemID}'" }));
                    ppb.AddButton($"Effect|{effectKey}|Remove", PPLocalizedResources.EffectProp_Remove);
                    ppb.AddSeparator();
                }
            }




            ppb.AddText(new SingleLineLabel(PPLocalizedResources.Effect_Add_Title, 20));
            var availableEffectNames = localizedEffectDisplayName
                .Where(c => EffectHelper.EffectsProviderEnum.TryGetValue(c.Key, out var factory)
                    && CanSelectEffectProvider(factory(), clip.GetEffectSelectionTarget()))
                .ToDictionary(c => c.Key, c => c.Value);
            ppb.AddPicker("NewEffectType", PPLocalizedResources.Add_Effect_Select, availableEffectNames.Values.ToArray(), availableEffectNames.Values.FirstOrDefault());
            ppb.AddButton("AddEffect", PPLocalizedResources.Add_Effect);

            ppb.PropertyChanged += GuardPanelChangeAsync(async (s, e) =>
            {
                if (e.Id.StartsWith("Effect|"))
                {
                    var parts = e.Id.Split('|');
                    if (parts.Length >= 3)
                    {
                        string effectKey = parts[1];
                        string paramName = parts[2];

                        if (paramName == "Remove")
                        {
                            if (clip.Effects != null && clip.Effects.ContainsKey(effectKey))
                            {
                                clip.Effects.Remove(effectKey);
                                handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                                return;
                            }
                        }

                        if (clip.Effects != null && clip.Effects.TryGetValue(effectKey, out var effect))
                        {
                            string strVal = e.Value?.ToString() ?? "";

                            // Handle Enabled / Index specially (not part of ParametersType)
                            if (paramName == "Enabled")
                            {
                                if (bool.TryParse(strVal, out var enabledVal))
                                {
                                    clip.Effects[effectKey] = EffectServices.ReCreateEffect(effect, null, enabledVal, null, page: page);
                                }
                                handler?.Invoke(s, e);
                                return;
                            }
                            if (paramName == "Index")
                            {
                                if (int.TryParse(strVal, out var indexVal))
                                {
                                    clip.Effects[effectKey] = EffectServices.ReCreateEffect(effect, null, null, indexVal, page: page);
                                }
                                handler?.Invoke(s, e);
                                return;
                            }

                            if (EffectHelper.EffectsProviderEnum.TryGetValue(effect.TypeName, out var providerFactory)
                                && providerFactory().ParametersType.TryGetValue(paramName, out var paramType))
                            {
                                try
                                {
                                    object? typedValue = null;
                                    switch (paramType)
                                    {
                                        case "ushort": typedValue = ushort.Parse(strVal); break;
                                        case "int": typedValue = int.Parse(strVal); break;
                                        case "float": typedValue = float.Parse(strVal); break;
                                        case "double": typedValue = double.Parse(strVal); break;
                                        case "bool": typedValue = e.Value is bool b ? b : bool.Parse(strVal); break;
                                        case "string": typedValue = strVal; break;
                                    }

                                    if (typedValue != null)
                                    {
                                        var newParams = new Dictionary<string, object>(effect.Parameters);
                                        newParams[paramName] = typedValue;
                                        clip.Effects[effectKey] = EffectServices.ReCreateEffect(effect, newParams, null, null, page: page);
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                }
                else if (e.Id == "AddEffect")
                {
                    if (ppb.Properties.TryGetValue("NewEffectType", out var typeObj) && typeObj is string locedTypeName)
                    {
                        var typeName = availableEffectNames.FirstOrDefault(c => c.Value == locedTypeName, new("unknown", "unknown")).Key;
                        IEffect? newEffect = null;
                        if (EffectHelper.EffectsProviderEnum.TryGetValue(typeName, out var creator))
                        {
                            try
                            {
                                var provider = creator();
                                if (!CanSelectEffectProvider(provider, clip.GetEffectSelectionTarget()))
                                {
                                    Log($"Rejected classic effect {typeName} for clip {clip.Id} ({clip.ClipType}).", "warning");
                                    return;
                                }
                                newEffect = provider.RestoreInstanceWithDefaultType();
                            }
                            catch (Exception ex)
                            {
                                Log(ex, $"create effect of type {typeName}", this);
                            }
                        }


                        if (newEffect != null)
                        {
                            string newKey = typeName;
                            clip.Effects ??= new Dictionary<string, IEffect>();

                            int maxIndex = 0;
                            if (clip.Effects.Count > 0)
                            {
                                foreach (var item in clip.Effects.Values)
                                {
                                    if (item.Index >= maxIndex) maxIndex = item.Index + 1;
                                }
                            }
                            newEffect.Index = maxIndex;

                            clip.Effects[newKey] = newEffect;
                            handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                            return;
                        }
                        else
                        {
                            Log($"Failed to create effect of type {typeName}.", "error");
                            throw new InvalidDataException($"Failed to create effect of type {typeName}.");
                        }
                    }
                }
                handler?.Invoke(s, e);
            });

            ppb.AddSeparator();
            ppb.AddText(new TitleAndDescriptionLineLabel(PPLocalizedResources.Effect_RenderOrder, PPLocalizedResources.Effect_RenderOrder_Hint));

            var orderContainer = new VerticalStackLayout { Spacing = 2, Padding = 5 };

            if (clip.Effects != null)
            {
                foreach (var effectKvp in clip.Effects.OrderBy(c => c.Value.Index))
                {
                    orderContainer.Children.Add(BuildEffectOrderItem(effectKvp.Key, effectKvp.Value, clip, localizedEffectDisplayName, handler));
                }
            }

            ppb.AddCustomChild(orderContainer);
            var panel = ppb.BuildWithScrollView();
            return panel;

        }

        private View BuildEffectOrderItem(string effectKey, IEffect effect, ClipElementUI clip, Dictionary<string, string> localizedEffectDisplayName, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            // Drag Drop Container
            var container = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection
                {
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition { Width = GridLength.Star }
                },
                Padding = new Thickness(5),
                BackgroundColor = Colors.Transparent
            };

            var dragHandle = new Label
            {
                Text = "⣿", // Grip icon
                FontSize = 20,
                VerticalOptions = LayoutOptions.Center,
                HorizontalOptions = LayoutOptions.Center,
                Margin = new Thickness(0, 0, 10, 0),
            };

            var nameLabel = new Label
            {
                Text = localizedEffectDisplayName.TryGetValue(effect.TypeName, out var name) ? name : effect.Name,
                VerticalOptions = LayoutOptions.Center,
                FontSize = 16
            };

            // Add Index for clarity
            var indexLabel = new Label
            {
                Text = $"[{effect.Index}]",
                VerticalOptions = LayoutOptions.Center,
                FontSize = 12,
                TextColor = Colors.Gray,
                Margin = new Thickness(10, 0, 0, 0)
            };

            var textStack = new HorizontalStackLayout
            {
                Children = { nameLabel, indexLabel },
                VerticalOptions = LayoutOptions.Center
            };

            var dragGesture = new DragGestureRecognizer();
            dragGesture.CanDrag = true;
            dragGesture.DragStarting += (s, e) => RunPanelAction(() =>
            {
                e.Data.Properties.Add("EffectKey", effectKey);
            });
            dragHandle.GestureRecognizers.Add(dragGesture);

            // Add Drop to the WHOLE container (so dropping anywhere on the item works)
            var dropGesture = new DropGestureRecognizer();
            dropGesture.AllowDrop = true;
            dropGesture.Drop += (s, e) => RunPanelAction(() =>
            {
                if (clip.Effects == null) return;
                if (e.Data.Properties.TryGetValue("EffectKey", out var sourceKeyObj) && sourceKeyObj is string sourceKey)
                {
                    if (sourceKey == effectKey) return;

                    // Swap Request
                    if (clip.Effects.TryGetValue(sourceKey, out var sourceEffect) && clip.Effects.TryGetValue(effectKey, out var targetEffect))
                    {
                        // Swap Index
                        int tIdx = targetEffect.Index;
                        int sIdx = sourceEffect.Index;

                        clip.Effects[sourceKey] = EffectServices.ReCreateEffect(sourceEffect, null, null, tIdx, page: page);
                        clip.Effects[effectKey] = EffectServices.ReCreateEffect(targetEffect, null, null, sIdx, page: page);

                        handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", null, null));
                    }
                }
            });
            container.GestureRecognizers.Add(dropGesture);

            container.Children.Add(dragHandle); // Col 0
            container.Children.Add(textStack); // Col 1
            Grid.SetColumn(textStack, 1);

            // Add visual feedback or border
            var frame = new Border
            {
                Content = container,
                Stroke = Colors.Gray,
                StrokeThickness = 0.5,
                Padding = 0,
                Margin = new Thickness(0, 2)
            };
            // Ensure gesture works on frame? Or just container? 
            // Better put Drop on Frame
            frame.GestureRecognizers.Add(dropGesture);

            return frame;
        }

        #endregion

    }
}
