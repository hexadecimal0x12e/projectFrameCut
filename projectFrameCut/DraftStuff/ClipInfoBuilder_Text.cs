using projectFrameCut.Render.Text;
using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.Render.ClipsAndTracks.Text;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Text.Json;
using static LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel;

namespace projectFrameCut.DraftStuff
{
    public partial class ClipInfoBuilder
    {
        #region text

        private async Task<View> BuildTextOptionTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            SaveTextStyleClipArguments(clip);
            string providerFrom = "";
            ITextClipStyleProvider? styleProvider;
            GetAndUpdateTextClipEntries(clip, out providerFrom, out styleProvider);

            if (styleProvider is null && !string.IsNullOrWhiteSpace(providerFrom))
                return new Label { Text = PPLocalizedResources.TextOption_StyleProvider_NotFound(providerFrom) };

            styleProvider ??= new BasicTextStyleProvider();

            var arguments = clip.EffectProviders?.Values.OfType<ClipArgumentProvider>().SingleOrDefault();
            bool IsBound(string id)
            {
                if (id.StartsWith("EffectProviderField|", StringComparison.Ordinal))
                    id = id[(id.LastIndexOf('|') + 1)..];
                return arguments?.TryGetFieldBinding(TextClipStyles.ArgumentPrefix + id, out _) == true
                    || styleProvider.Fields.TryGetValue(id, out var field) && field.IsDynamic;
            }

            var styleUI = TextStyleServices.GetUIProvider(styleProvider);
            var providerPpb = styleUI.CreateUI(styleProvider);
            var providerHost = new PropertyPanelBuilder();
            var fontItems = TextServices.LoadedFonts
                            .Select(x => x.Value)
                            .GroupBy(c => TextHelper.DetectTextLanguage(c.DisplayName))
                            .OrderByDescending(g => g.Count())
                            .SelectMany(g => g)
                            .ToList();
            providerHost.AddText(new SingleLineLabel(styleProvider.TypeName, 18, FontAttributes.Bold));
            providerHost.AddSeparator();

            // Add LayoutMode picker managed centrally via ITextClipStyleProvider.LayoutMode
            Dictionary<string, TextClipLayoutMode> LocalizedLayoutOptionKVP = new Dictionary<string, TextClipLayoutMode>
            {
                { PPLocalizedResources.TextOption_LayoutMode_FixedWidth, TextClipLayoutMode.FixedWidth },
                { PPLocalizedResources.TextOption_LayoutMode_FillClip, TextClipLayoutMode.FillClip },
                { PPLocalizedResources.TextOption_LayoutMode_FixedSize, TextClipLayoutMode.FixedSize },
            }; //FixedHeight mode is buggy so hide now
            providerHost
            .AppendWhen(styleUI.ShowLayoutModePicker,
                c => c.AddPicker("LayoutMode", PPLocalizedResources.TextOption_LayoutMode, LocalizedLayoutOptionKVP.Keys.ToArray(), LocalizedLayoutOptionKVP.ReverseLookup(styleProvider.LayoutMode, PPLocalizedResources.TextOption_LayoutMode_FixedWidth), picker =>
                {
#if iDevices
                    picker.Closed += (s, e) =>
                    {
                        if (picker.SelectedItem is string modeStr && !string.IsNullOrWhiteSpace(modeStr))
                        {
                            if (LocalizedLayoutOptionKVP.TryGetValue(modeStr, out var parsedMode))
                                styleProvider.LayoutMode = parsedMode;
                            HandlePanelChange(styleProvider, new PropertyPanelPropertyChangedEventArgs("LayoutMode", styleProvider.LayoutMode.ToString(), null));
                        }
                    };
#else
                    picker.SelectedIndexChanged += (s, e) => RunPanelAction(() =>
                    {
                        if (picker.SelectedItem is string modeStr && !string.IsNullOrWhiteSpace(modeStr))
                        {
                            if (LocalizedLayoutOptionKVP.TryGetValue(modeStr, out var parsedMode))
                                styleProvider.LayoutMode = parsedMode;
                            HandlePanelChange(styleProvider, new PropertyPanelPropertyChangedEventArgs("LayoutMode", styleProvider.LayoutMode.ToString(), null));
                        }
                    });
#endif
                })
            )
            .AppendWhen(styleUI.ShowDefaultTextEditor,
                c => c.AddCustomChild(
                (c) =>
                {
                    var editor = new Editor
                    {
                        MinimumHeightRequest = 150,
                        Text = styleProvider.BasicText,
                        IsSpellCheckEnabled = true,
                        IsTextPredictionEnabled = true,
                        Placeholder = PPLocalizedResources.TextOption_Content_Placeholder
                    };
                    editor.Unfocused += (_, _) => RunPanelAction(() => c(editor.Text));
                    return editor;
                },
                "Text", styleProvider.BasicText)
                .AddButton(Localized._Apply, (_, _) => RunPanelAction(() => { }))
            )
            .AppendWhen(styleUI.ShowFontPicker,
                c => c.AddDialogFontPicker(
                "FontFamily",
                PPLocalizedResources.TextOption_Font,
                PPLocalizedResources.TextOption_Font,
                styleProvider.GetParameters().TryGetValue("FontFamily", out var selectedFontName) ? selectedFontName : null,
                fontItems,
                page,
                font =>
                {
                    if (font.InnerFont is not null)
                        TextClipFontRegistry.RegisterFontFace(font.InnerFont);
                    else if (!string.IsNullOrWhiteSpace(font.Path))
                        TextClipFontRegistry.AddFont(font.Path);

                    HandlePanelChange(styleProvider, new PropertyPanelPropertyChangedEventArgs("FontFamily", font.FontName, styleProvider.GetParameters().TryGetValue("FontFamily", out var f) ? f : string.Empty));
                },
                TextServices.RenderFontPreviewAsync)
            )
            .AddFromAnother(providerPpb, styleProvider)
            .AddSeparator()
            .AddButton(Localized.TextStyles_Save, async (_, _) => await RunPanelActionAsync(async () => await TextStyleServices.SaveFromClipAsync(page, clip, styleProvider)))
            .AddButton(PPLocalizedResources.TextOption_ChangeStyle, async (_, _) => await RunPanelActionAsync(async () =>
            {
                var available = TextStyleServices.GetAvailableTextStyleProviders();
                if (available.Count == 0) return;

                var styleNames = available.Keys.ToArray();
                var currentStyle = styleProvider.TypeName;
                var picked = await page.DisplayActionSheetAsync(
                    PPLocalizedResources.TextOption_ChangeStyle, null, null, styleNames);

                if (string.IsNullOrWhiteSpace(picked)) return;
                if (!available.TryGetValue(picked, out var factory)) return;

                var newProvider = factory();
                if (newProvider.FromPlugin == styleProvider.FromPlugin && newProvider.TypeName == currentStyle) return;
                foreach (var (key, argument) in styleProvider.Fields)
                {
                    if (newProvider.SettableFields.TryGetValue(key, out var descriptor)
                        && descriptor.FieldType.BaseType() == argument.FieldType.BaseType())
                        newProvider.HandleSettableFieldsChange(descriptor, argument.GetGetter()(), out _);
                }
                // 保留基础文本
                newProvider.BasicText = styleProvider.BasicText;
                // 保留布局模式和换行宽度
                newProvider.GetParameters()["LayoutMode"] = styleProvider.LayoutMode.ToString();
                if (styleProvider.GetParameters().TryGetValue("WrappingWidth", out var ww) && !string.IsNullOrWhiteSpace(ww))
                    newProvider.GetParameters()["WrappingWidth"] = ww;
                if (styleProvider.GetParameters().TryGetValue("TextStyleManualSize", out var ms) && !string.IsNullOrWhiteSpace(ms))
                    newProvider.GetParameters()["TextStyleManualSize"] = ms;

                // 测量新样式的自然尺寸
                var newEntries = newProvider.BuildEntries();
                var newRect = TextServices.MeasureBounds(newEntries, 1920, 1080);
                var newW = Math.Max(1, (int)Math.Ceiling(newRect.Width));
                var newH = Math.Max(1, (int)Math.Ceiling(newRect.Height));

                // 持久化新样式到 clip
                clip.ExtraData ??= new();
                clip.ExtraData[TextStyleProviderFromKey] = newProvider.FromPlugin;
                clip.ExtraData[TextStyleProviderTypeKey] = newProvider.TypeName;
                TextClipStyles.Save(newProvider, clip.ExtraData);
                SyncTextStyleClipArguments(clip, newProvider);
                clip.ExtraData["TextEntries"] = newEntries.ToList();

                clip.TargetWidth = newW;
                clip.TargetHeight = newH;
                clip.IsMoveable = true;
                clip.IsHorizontalResizable = newProvider.IsHorizontalResizable;
                clip.IsVerticalResizable = newProvider.IsVerticalResizable;
                clip.CanSnapWhileResizing = newProvider.CanSnapWhileResizing;

                handler?.Invoke(new(), new PropertyPanelPropertyChangedEventArgs("TextStyleChanged", newProvider, newProvider));
            }))
            .AddButton(PPLocalizedResources.TextOption_ReLayout, (_, _) => RunPanelAction(() =>
            {
                // 清除所有布局约束，强制重新测量文本的自然尺寸
                styleProvider.GetParameters().Remove("WrappingWidth");
                styleProvider.GetParameters().Remove("TextStyleManualSize");
                styleProvider.GetParameters().Remove("FixedHeightValue");
                styleProvider.LayoutMode = TextClipLayoutMode.FillClip;

                // 重新测量文本的自然宽高
                var resetEntries = styleProvider.BuildEntries();
                var resetRect = TextServices.MeasureBounds(resetEntries, 1920, 1080);
                var resetW = Math.Max(1, (int)Math.Ceiling(resetRect.Width));
                var resetH = Math.Max(1, (int)Math.Ceiling(resetRect.Height));

                clip.TargetWidth = resetW;
                clip.TargetHeight = resetH;
                clip.IsMoveable = true;
                clip.IsHorizontalResizable = styleProvider.IsHorizontalResizable;
                clip.IsVerticalResizable = styleProvider.IsVerticalResizable;
                clip.CanSnapWhileResizing = styleProvider.CanSnapWhileResizing;

                clip.ExtraData ??= new();
                // 持久化更新后的参数
                TextClipStyles.Save(styleProvider, clip.ExtraData);
                SyncTextStyleClipArguments(clip, styleProvider);

                if (resetEntries.Length > 0)
                {
                    clip.ExtraData["TextEntries"] = resetEntries.ToList();
                    handler?.Invoke(new(), new PropertyPanelPropertyChangedEventArgs("TextEntries", resetEntries, resetEntries));
                }
            }), (c) => c.TextColor = Color.FromArgb("#FF8080"));

            foreach (var (id, control) in providerHost.Components.Concat(providerPpb.Components))
            {
                if (IsBound(id)) control.IsEnabled = false;
            }

            void HandlePanelChange(object? s, PropertyPanelPropertyChangedEventArgs e)
            {
                if (s is not ITextClipStyleProvider provider || IsBound(e.Id)) return;

                // 字体变更时，确保 FontFace 已在 TextClipFontRegistry 中注册，
                // 避免 TextLayoutPipeline.ResolveFont 回退到 fallback 字体导致测量异常。
                if (e.Id == "FontFamily")
                {
                    var fontName = e.Value?.ToString();
                    if (!string.IsNullOrWhiteSpace(fontName) && !TextClipFontRegistry.TryGetFont(fontName, out _))
                    {
                        if (TextServices.LoadedFonts.TryGetValue(fontName, out var fontItem))
                        {
                            if (fontItem.InnerFont is not null)
                                TextClipFontRegistry.RegisterFontFace(fontItem.InnerFont);
                            else if (!string.IsNullOrWhiteSpace(fontItem.Path))
                                TextClipFontRegistry.AddFont(fontItem.Path);
                        }
                    }
                }

                // Text changes are managed centrally by ClipInfoBuilder rather than
                // each individual style provider.
                if (e.Id == "Text")
                {
                    provider.BasicText = e.Value?.ToString() ?? string.Empty;
                    provider.GetParameters()["Text"] = provider.BasicText;
                }

                (var newW, var newH) = styleUI.HandlePropertyPanelChange(provider, e);
                TextClipStyles.Save(provider, clip.ExtraData);
                SyncTextStyleClipArguments(clip, provider);
                clip.TargetWidth = newW > 0 ? newW : clip.TargetWidth;
                clip.TargetHeight = newH > 0 ? newH : clip.TargetHeight;
                clip.IsMoveable = true;
                clip.IsHorizontalResizable = provider.IsHorizontalResizable;
                clip.IsVerticalResizable = provider.IsVerticalResizable;
                clip.CanSnapWhileResizing = provider.CanSnapWhileResizing;
                var updatedEntries = provider.BuildEntries();
                clip.ExtraData["TextEntries"] = updatedEntries.ToList();
                handler?.Invoke(new(), new PropertyPanelPropertyChangedEventArgs("TextEntries", updatedEntries, updatedEntries));
            }
            ;
            providerHost.PropertyChanged += GuardPanelChange((_, e) => HandlePanelChange(styleProvider, e));

            return providerHost.BuildWithScrollView();
        }

        private static void GetAndUpdateTextClipEntries(ClipElementUI clip, out string? providerFrom, out ITextClipStyleProvider? styleProvider)
        {
            clip.ExtraData ??= new Dictionary<string, object>();


            string? ReadStringValue(object? raw)
            {
                if (raw is string s) return s;
                if (raw is JsonElement elem && elem.ValueKind == JsonValueKind.String) return elem.GetString();
                return raw?.ToString();
            }

            providerFrom = clip.ExtraData.TryGetValue(TextStyleProviderFromKey, out var providerFromObj) ? ReadStringValue(providerFromObj) : null;
            var providerType = clip.ExtraData.TryGetValue(TextStyleProviderTypeKey, out var providerTypeObj) ? ReadStringValue(providerTypeObj) : null;

            styleProvider = null;
            if (!string.IsNullOrWhiteSpace(providerFrom) && !string.IsNullOrWhiteSpace(providerType))
            {
                styleProvider = TextClipStyles.Restore(clip.ExtraData);

                var rebuiltEntries = styleProvider?.BuildEntries();
                if (rebuiltEntries is { Length: > 0 })
                {
                    clip.ExtraData["TextEntries"] = rebuiltEntries.ToList();
                    //handler?.Invoke(new(), new PropertyPanelPropertyChangedEventArgs("TextEntries", rebuiltEntries, rebuiltEntries));
                }

                if (styleProvider != null)
                {
                    clip.IsMoveable = true;
                    clip.IsHorizontalResizable = styleProvider.IsHorizontalResizable;
                    clip.IsVerticalResizable = styleProvider.IsVerticalResizable;
                    clip.CanSnapWhileResizing = styleProvider.CanSnapWhileResizing;
                }
            }
        }

        #endregion
    }
}
