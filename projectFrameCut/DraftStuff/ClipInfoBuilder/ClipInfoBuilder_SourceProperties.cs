using CommunityToolkit.Maui.Storage;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationPluginBase.Effect;
using projectFrameCut.Asset;
using projectFrameCut.Controls;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.InteractableEditor;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.VectorContent;
using projectFrameCut.Render.VectorContent.Components;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Render.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using static LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel;
using Path = System.IO.Path;
using CommunityToolkit.Maui.Views;

namespace projectFrameCut.DraftStuff;

public partial class ClipInfoBuilder
{
#if WINDOWS
    private bool ttsPreviewInProgress;
#endif
    private const string SolidColorOutputWidthKey = "SolidColorOutputWidth";
    private const string SolidColorOutputHeightKey = "SolidColorOutputHeight";
    private const string SolidColorUseFixedOutputSizeKey = "SolidColorUseFixedOutputSize";

    private static bool IsTtsSourceClip(ClipElementUI clip) => clip.ClipType == ClipMode.AudioClip
        && (clip.TypeName == nameof(TtsClip) || clip.ExtraData?.ContainsKey(TtsClip.SourceKey) == true);

    private async Task<View> BuildSourcePropertiesTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
    {
        bool isTts = IsTtsSourceClip(clip);
        View? properties = clip.ClipType switch
        {
            ClipMode.ProjectReferenceClip => BuildProjectReferenceProperties(clip),
            ClipMode.VideoClip => BuildVideoSourcePropertiesTab(clip, handler),
            ClipMode.SolidColorClip => BuildSolidColorSourcePropertiesTab(clip, handler),
            ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip => BuildVectorSourcePropertiesTab(clip, handler),
            ClipMode.TextClip or ClipMode.SubtitleClip => BuildVectorAntiAliasProperties(clip, handler, false).Build(),
            ClipMode.AudioClip when isTts => BuildTtsSourceProperties(clip, handler),
            _ => null
        };
        var layout = new VerticalStackLayout { Spacing = 8 };
        var r = Setting.SettingManager.SettingsManager.SettingLocalizedResources;
        string[] labels = [r.Render_DynamicCalculationGlobal, r.Render_DynamicCalculationOriginal, r.Render_DynamicCalculation];
        string[] modes = ["global", "original", "dynamic"];
        var modePanel = new PropertyPanelBuilder().AddPicker(DynamicEffectCalculation.ModeKey, r.Render_DynamicCalculationMode,
            labels, labels[Math.Max(0, Array.IndexOf(modes, DynamicEffectCalculation.Mode(clip.ExtraData)))]);
        modePanel.PropertyChanged += GuardPanelChange((s, e) =>
        {
            clip.ExtraData ??= new();
            clip.ExtraData[DynamicEffectCalculation.ModeKey] = modes[Math.Max(0, Array.IndexOf(labels, e.Value?.ToString()))];
            RebuildAllEffects(clip);
            handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("__EFFECT_BINDING_CHANGED__", clip, null));
        });
        layout.Children.Add(modePanel.Build());
        if (properties is not null) layout.Children.Add(properties);
        if (EnsureClipArgumentProvider(clip, page) is { InFields.Count: > 0 } arguments)
        {
            void Changed()
            {
                SaveClipArguments(clip);
                RebuildAllEffects(clip);
                handler.Invoke(this, new PropertyPanelPropertyChangedEventArgs("__EFFECT_BINDING_CHANGED__", clip, null));
            }

            var panel = new PropertyPanelBuilder();
            EffectProviderUIHelper.BuildUI(arguments, panel, new ClipBindingHost(clip, arguments, page, Changed),
                isTts ? arguments.InFields.Keys.Where(id => id.StartsWith(TtsClip.ArgumentPrefix, StringComparison.Ordinal)).ToHashSet() : null);
            panel.PropertyChanged += GuardPanelChange((_, e) =>
            {
                var update = EffectProviderUIHelper.HandleChange(arguments, e);
                if (update.newFields is null) return;
                arguments.Fields = update.newFields;
                Changed();
            });
            layout.Children.Add(new PropertyPanelBuilder()
                .AddCollapsibleSection(Localized.Effect_Stage_Parameters,
                    p => p.AddCustomChild(panel.Build()), defaultExpanded: isTts || clip.ClipType == ClipMode.MaskClip)
                .Build());
        }
        if (clip.SupportedStages.Contains(EffectStage.SourceReplacement))
        {
            var sourceReplacement = await BuildEffectStagePanel(clip, handler, EffectStage.SourceReplacement);
            layout.Children.Add(new PropertyPanelBuilder()
                .AddCollapsibleSection(Localized.Effect_Stage_SourceReplacement,
                    p => p.AddCustomChild(sourceReplacement.Build(new VerticalStackLayout { Spacing = 10 })),
                    defaultExpanded: false, contentPadding: new Thickness(0))
                .Build());
        }
        return new ScrollView { Content = layout };
    }

    private View BuildTtsSourceProperties(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
    {
        string text = clip.ExtraData?.GetValueOrDefault(TtsClip.TextKey)?.ToString() ?? "";
        var panel = new PropertyPanelBuilder()
        .AddText(new Label { Text = PPLocalizedResources.Tts_CopyrightWarning, TextColor = Colors.Yellow, FontSize = 16 })
        .AddCustomChild(PPLocalizedResources.Tts_DefaultText, update =>
        {
            var editor = new Editor { Text = text, MinimumHeightRequest = 90, AutoSize = EditorAutoSizeOption.TextChanges };
            editor.Unfocused += (_, _) => RunPanelAction(() => update(editor.Text ?? ""));
#if WINDOWS
            var preview = new Button { Text = PPLocalizedResources.Tts_Preview, HorizontalOptions = LayoutOptions.End };
            preview.Clicked += async (_, _) => await RunPanelActionAsync(async () =>
            {
                if (ttsPreviewInProgress) return;
                ttsPreviewInProgress = true;
                preview.IsEnabled = false;
                using var cancellation = new CancellationTokenSource();
                void Stop(object? sender, EventArgs e) => cancellation.Cancel();
                page.Disappearing += Stop;
                try { await PreviewTtsAsync(clip, editor.Text, cancellation.Token); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                finally
                {
                    page.Disappearing -= Stop;
                    ttsPreviewInProgress = false;
                    preview.IsEnabled = true;
                }
            });
            return new VerticalStackLayout { Spacing = 6, Children = { editor, preview } };
#else
            return editor;
#endif
        }, TtsClip.TextKey, text);
        panel.PropertyChanged += GuardPanelChange((s, e) =>
        {
            string value = e.Value?.ToString() ?? "";
            if (value == text) return;
            text = value;
            (clip.ExtraData ??= new())[TtsClip.TextKey] = value;
            handler.Invoke(s, new PropertyPanelPropertyChangedEventArgs(TtsClip.TextKey, clip, null));
        });
        return panel.Build();
    }

#if WINDOWS
    private static async Task PreviewTtsAsync(ClipElementUI clip, string? text, CancellationToken token)
    {
        var dto = CreateArgumentDto(clip);
        using var wave = new MemoryStream();
        await Task.Run(async () =>
        {
            using var owner = (TtsClip)PluginManager.CreateClip(JsonSerializer.SerializeToElement(dto));
            var (source, arguments) = owner.GetSynthesisSettings();
            if (string.IsNullOrWhiteSpace(text))
            {
                var voice = source is projectFrameCut.ApplicationAPIBase.Text.WindowsTtsSource windows
                    ? windows.GetVoiceInfo(arguments) : (Name: owner.SourceId, Language: (string?)null);
                var locales = ISimpleLocalizerBase_PropertyPanel.GetMapping();
                var locale = voice.Language is { Length: > 0 } language ? locales.GetValueOrDefault(language) : null;
                if (locale is null && voice.Language is { Length: > 0 } tag)
                {
                    string root = tag.Split('-')[0];
                    if (tag is "zh-HK" or "zh-MO" or "zh-Hant") locale = locales.GetValueOrDefault("zh-TW");
                    locale ??= locales.FirstOrDefault(p => p.Key.Split('-')[0].Equals(root, StringComparison.OrdinalIgnoreCase)).Value;
                }
                text = (locale ?? locales["en-US"]).Tts_PreviewText(voice.Name);
            }
            var samples = await source.SynthesizeAsync(text, arguments, token).ConfigureAwait(false);
            int count = samples.SampleCount;
            if (count == 0) return;
            var channels = Enumerable.Range(0, samples.channelCount).Select(samples.GetSamples).ToArray();
            short blockAlign = checked((short)(channels.Length * sizeof(short)));
            int bytes = checked(count * blockAlign);
            wave.Capacity = checked(44 + bytes);
            using var writer = new BinaryWriter(wave, Encoding.UTF8, leaveOpen: true);
            writer.Write("RIFF"u8);
            writer.Write(36 + bytes);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)channels.Length);
            writer.Write(samples.SamplePerSecond);
            writer.Write(samples.SamplePerSecond * blockAlign);
            writer.Write(blockAlign);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(bytes);
            for (int i = 0; i < count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                foreach (var channel in channels)
                    writer.Write((short)Math.Clamp(channel[i] * 32768f, short.MinValue, short.MaxValue));
            }
        }, token);
        if (wave.Length == 0) return;
        token.ThrowIfCancellationRequested();
        wave.Position = 0;
        using var input = wave.AsRandomAccessStream();
        using var media = global::Windows.Media.Core.MediaSource.CreateFromStream(input, "audio/wav");
        using var player = new global::Windows.Media.Playback.MediaPlayer();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.MediaEnded += (_, _) => completion.TrySetResult();
        player.MediaFailed += (_, e) => completion.TrySetException(new InvalidOperationException(e.ErrorMessage));
        player.Source = media;
        player.Play();
        await completion.Task.WaitAsync(token);
    }
#endif

    private View BuildVideoSourcePropertiesTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
    {
        var targetVideoClip = page.GetLoadedClipInstance(clip.Id) as VideoClip;
        ExternalVideoSourceDescriptor? externalSource = null;
        if (RemoteRpcVideoSource.IsExternalPath(clip.SourcePath)
            && (ProjectExternalVideoSource.TryGetDescriptor(clip.SourcePath!, out var source)
                || RemoteRpcVideoSource.TryGetDescriptor(clip.SourcePath!, out source)))
            externalSource = source;
        var mediaResources = PPLocalizedResources.General_VideoCodec_SourceInfo.StartsWith("Unset localization item:", StringComparison.Ordinal)
            ? ISimpleLocalizerBase_PropertyPanel.GetMapping()["zh-CN"] : PPLocalizedResources;

        string GetVideoSourceText()
        {
            if (string.IsNullOrWhiteSpace(clip.SourcePath)) return Localized._Unknown;
            if (externalSource is { } descriptor)
            {
                var name = string.IsNullOrWhiteSpace(descriptor.Name) ? descriptor.SourceId : descriptor.Name;
                if (!string.IsNullOrWhiteSpace(descriptor.ClientName) && descriptor.ClientName != name)
                    name += $"\n{descriptor.ClientName}";
                var info = new List<string>();
                if (descriptor.Width > 0 && descriptor.Height > 0) info.Add($"{descriptor.Width}\u00D7{descriptor.Height}");
                if (double.IsFinite(descriptor.Fps) && descriptor.Fps > 0) info.Add($"{descriptor.Fps:0.###} fps");
                if (descriptor.TotalFrames >= 0) info.Add(mediaResources.General_VideoCodec_FrameCount(descriptor.TotalFrames));
                return info.Count == 0 ? name : $"{name}\n{string.Join(" \u00B7 ", info)}";
            }

            if (clip.SourcePath.StartsWith("$"))
            {
                return page.GlobalAssetSnapshot.TryGetValue(clip.SourcePath.Substring(1), out var asset)
                    ? $"{Localized.DraftPage_CenterMenuBar_Asset}: {asset.Name}({asset.Path})"
                    : $"Unknown asset: {clip.SourcePath.Substring(1)}";
            }

            return clip.SourcePath.StartsWith('#') ? clip.SourcePath : System.IO.Path.GetFullPath(clip.SourcePath);
        }

        string currentVideoDecoderId = ReadStringValue(clip.ExtraData?.GetValueOrDefault("TargetDecoder")
            ?? clip.ExtraData?.GetValueOrDefault("targetdecoder"), "auto");
        currentVideoDecoderId = PluginManager.NormalizeVideoDecoderName(currentVideoDecoderId);
        if (string.IsNullOrWhiteSpace(currentVideoDecoderId))
        {
            currentVideoDecoderId = "auto";
        }

        var videoDecoderOptionLabelToId = new Dictionary<string, string>
        {
            [PPLocalizedResources.General_VideoCodec_TargetMode_Auto] = "auto",
            ["FP16"] = "DecoderContextFP16",
            ["FP16 (HW)"] = "DecoderContextHWFP16",
            ["FP16 HDR"] = "HDRDecoderContextFP16",
        };
        var allVideoDecoderOptionLabelToId = new Dictionary<string, string>(videoDecoderOptionLabelToId)
        {
            [PPLocalizedResources.General_VideoCodec_TargetMode_http] = "HttpDecoderContext",
            [PPLocalizedResources.General_VideoCodec_TargetMode_rpsv] = "RawPictureSequenceStreamVideoDecoderContext",
            [PPLocalizedResources.General_VideoCodec_TargetMode_ffmpegDevices] = "FFmpegDeviceDecoderContext",
        };

        string GetVideoTargetFormatText()
        {
            if (externalSource is null)
            {
                var id = targetVideoClip?.DecoderName ?? (currentVideoDecoderId == "auto" ? null : currentVideoDecoderId);
                return id is null ? Localized._Unknown : allVideoDecoderOptionLabelToId.ReverseLookup(id, PPLocalizedResources.General_VideoCodec_TargetMode_Unknown(id));
            }

            var decoder = targetVideoClip?.Decoder;
            string format = decoder is IHDRVideoSource { HasHdrContent: true } || decoder is null && externalSource.SupportsHdr
                ? "FP16 HDR" : "FP16";
            return externalSource.SupportsAlpha ? $"{format} \u00B7 Alpha" : format;
        }

        if (!videoDecoderOptionLabelToId.Values.Contains(currentVideoDecoderId, StringComparer.Ordinal))
        {
            videoDecoderOptionLabelToId[PPLocalizedResources.General_VideoCodec_TargetMode_Unknown(currentVideoDecoderId)] = currentVideoDecoderId;
        }

        string selectedVideoDecoderLabel = videoDecoderOptionLabelToId
            .FirstOrDefault(kv => string.Equals(kv.Value, currentVideoDecoderId, StringComparison.Ordinal)).Key
            ?? PPLocalizedResources.General_VideoCodec_TargetMode_Auto;

        var panel = new PropertyPanelBuilder()
            .AddText(new SingleLineLabel(PPLocalizedResources.General_VideoCodec, 20))
            .AppendWhen(!(clip.SourcePath?.StartsWith("#") ?? false),
                c => c.AddPicker("videoTargetDecoderMode", PPLocalizedResources.General_VideoCodec_TargetMode,
                        videoDecoderOptionLabelToId.Keys.ToArray(), selectedVideoDecoderLabel)
                    .AppendWhen(targetVideoClip?.Decoder is IHDRVideoSource { HasHdrContent: true },
                        p => p.AddSlider("hdrBrightnessOffset", PPLocalizedResources.General_VideoCodec_HDRBrightnessOffset,
                            -1, 1, targetVideoClip?.HDRBrightnessOffset ?? 0, eventCallMode: SliderUpdateEventCallMode.OnMouseUp)),
                c => c.AddCustomChild(PPLocalizedResources.General_VideoCodec_TargetMode,
                    new Label { Text = GetVideoTargetFormatText() }))
            .AddCustomChild(externalSource is null ? PPLocalizedResources.General_VideoCodec_Source : mediaResources.General_VideoCodec_SourceInfo,
                new Label { Text = GetVideoSourceText(), LineBreakMode = LineBreakMode.WordWrap });

        panel.PropertyChanged += GuardPanelChange((s, e) =>
        {
            clip.ExtraData ??= new();
            switch (e.Id)
            {
                case "videoTargetDecoderMode":
                    currentVideoDecoderId = videoDecoderOptionLabelToId.GetValueOrDefault(e.Value?.ToString() ?? "", currentVideoDecoderId);
                    clip.ExtraData["TargetDecoder"] = currentVideoDecoderId;
                    Log($"Changed decoder for clip {clip.Id} to {currentVideoDecoderId}.");
                    break;
                case "hdrBrightnessOffset":
                    clip.ExtraData["HDRBrightnessOffset"] = Convert.ToDouble(e.Value ?? 0d);
                    break;
                default:
                    return;
            }
            handler?.Invoke(s, e);
        });
        return panel.Build();
    }

    private View BuildSolidColorSourcePropertiesTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
    {
        object? GetSolidColorRawValue(string key)
        {
            if (clip.ExtraData == null)
            {
                return null;
            }

            if (clip.ExtraData.TryGetValue(key, out var value))
            {
                return value;
            }

            return clip.ExtraData.TryGetValue(key.ToLowerInvariant(), out var lowerValue)
                ? lowerValue
                : null;
        }

        Color ResolveSolidColorFromExtraData()
        {
            int r16 = Math.Clamp(ReadIntValue(GetSolidColorRawValue("R"), ushort.MaxValue), ushort.MinValue, ushort.MaxValue);
            int g16 = Math.Clamp(ReadIntValue(GetSolidColorRawValue("G"), ushort.MaxValue), ushort.MinValue, ushort.MaxValue);
            int b16 = Math.Clamp(ReadIntValue(GetSolidColorRawValue("B"), ushort.MaxValue), ushort.MinValue, ushort.MaxValue);
            float a = Math.Clamp(ReadFloatValue(GetSolidColorRawValue("A"), 1f), 0f, 1f);

            return Color.FromRgba(r16 / 65535.0, g16 / 65535.0, b16 / 65535.0, a);
        }

        void SaveSolidColorToExtraData(Color color)
        {
            clip.ExtraData ??= new Dictionary<string, object>();
            clip.ExtraData["R"] = (ushort)Math.Clamp((int)Math.Round(color.Red * ushort.MaxValue), ushort.MinValue, ushort.MaxValue);
            clip.ExtraData["G"] = (ushort)Math.Clamp((int)Math.Round(color.Green * ushort.MaxValue), ushort.MinValue, ushort.MaxValue);
            clip.ExtraData["B"] = (ushort)Math.Clamp((int)Math.Round(color.Blue * ushort.MaxValue), ushort.MinValue, ushort.MaxValue);
            clip.ExtraData["A"] = (float)Math.Clamp(color.Alpha, 0f, 1f);
        }

        string currentSolidColorHex = ToArgbHex(ResolveSolidColorFromExtraData());
        int valW = clip.TargetWidth > 0 ? clip.TargetWidth
            : ReadIntExtraData(clip.ExtraData, SolidColorOutputWidthKey, page.ProjectInfo.RelativeWidth);
        int valH = clip.TargetHeight > 0 ? clip.TargetHeight
            : ReadIntExtraData(clip.ExtraData, SolidColorOutputHeightKey, page.ProjectInfo.RelativeHeight);

        var panel = new PropertyPanelBuilder()
            .AddText(new SingleLineLabel(PPLocalizedResources.General_SolidColor, 20))
            .AddCustomChild(PPLocalizedResources.General_Color,
                invoker => BuildColorPropertyView(currentSolidColorHex, Colors.White, invoker), "solidColor", currentSolidColorHex)
            .AddPositionTupleInputBox("place", new SingleLineLabel(PPLocalizedResources.General_LocationAndSize, 20), PositionTupleMode.XYWH, (clip.TargetX, clip.TargetY, valW, valH), entryWidth: 70)
            .AddSlider("rotationDeg", PPLocalizedResources.General_Rotation, 0, 360, VideoClipRotation.Normalize(clip.Rotation));

        panel.PropertyChanged += GuardPanelChange((s, e) =>
        {
            clip.ExtraData ??= new();
            switch (e.Id)
            {
                case "solidColor":
                    SaveSolidColorToExtraData(ParseArgbOrFallback(e.Value?.ToString(), Colors.White));
                    break;
                case "place_X":
                    clip.TargetX = (int)Math.Round(Convert.ToDouble(e.Value));
                    break;
                case "place_Y":
                    clip.TargetY = (int)Math.Round(Convert.ToDouble(e.Value));
                    break;
                case "place_W":
                    clip.TargetWidth = Math.Max(1, (int)Math.Round(Convert.ToDouble(e.Value)));
                    clip.ExtraData[SolidColorOutputWidthKey] = clip.TargetWidth;
                    clip.ExtraData[SolidColorUseFixedOutputSizeKey] = true;
                    break;
                case "place_H":
                    clip.TargetHeight = Math.Max(1, (int)Math.Round(Convert.ToDouble(e.Value)));
                    clip.ExtraData[SolidColorOutputHeightKey] = clip.TargetHeight;
                    clip.ExtraData[SolidColorUseFixedOutputSizeKey] = true;
                    break;
                case "rotationDeg":
                    if (e.Value is not double deg) return;
                    clip.Rotation = VideoClipRotation.Normalize((float)deg);
                    break;
                default:
                    return;
            }
            handler?.Invoke(s, e);
        });
        return panel.Build();
    }

    private View BuildVectorSourcePropertiesTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> changed)
    {
        var layout = new VerticalStackLayout { Spacing = 8, Padding = 8 };
        var components = VectorComponentSerializer.Read(clip.ExtraData);
        var properties = new VerticalStackLayout { Spacing = 8 };
        var selector = new Picker { Title = Localized.VectorContentEditorView_Components, ItemsSource = components.Select(c => c.Name).ToList() };
        bool timedGroup = clip.ExtraData.ContainsKey(VectorComponentClip.ChildrenKey);
        void Save(bool bounds = false)
        {
            VectorClipServices.SetDefinition(page, clip, components, bounds && clip.ClipType == ClipMode.VectorComponentClip);
            changed.Invoke(this, new PropertyPanelPropertyChangedEventArgs("vectorComponent", null, null));
        }
        void ShowComponent()
        {
            properties.Children.Clear();
            if (selector.SelectedIndex < 0 || selector.SelectedIndex >= components.Count) return;
            var component = components[selector.SelectedIndex];
            var name = new Entry { Text = component.Name, Placeholder = Localized.VectorContentEditorView_Name };
            name.Unfocused += (_, _) => RunPanelAction(() => { component.Name = name.Text; Save(); });
            if (components.Count > 1) properties.Children.Add(name);
            var handler = VectorClipServices.GetHandler(component);
            if (component is ComponentGroup group)
            {
                var builder = new PropertyPanelBuilder();
                foreach (string field in timedGroup
                    ? new[] { "Rotation" }
                    : clip.ClipType == ClipMode.VectorCanvasClip
                        ? new[] { "RelativeX", "RelativeY", "Width", "Height", "Rotation", "Opacity" }
                        : new[] { "Width", "Height", "Rotation" })
                    builder.AddEntry(field, field, group.Parameters.GetFloat(field, field switch
                    {
                        "RelativeX" or "RelativeY" => 0.5f,
                        "Width" or "Height" => 0.3f,
                        "Opacity" => 1f,
                        _ => 0f
                    }).ToString(CultureInfo.InvariantCulture), "");
                builder.PropertyChanged += GuardPanelChange((_, e) =>
                {
                    if (float.TryParse(e.Value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    { group.Parameters[e.Id] = value; Save(true); }
                });
                properties.Children.Add(builder.Build());
                if (clip.ClipType == ClipMode.VectorCanvasClip)
                {
                    void AddChildren(ComponentGroup parent)
                    {
                        foreach (var child in parent.Children)
                        {
                            properties.Children.Add(new Label { Text = child.Name });
                            if (child is ComponentGroup nested)
                            {
                                var nestedBuilder = new PropertyPanelBuilder();
                                foreach (string field in new[] { "RelativeX", "RelativeY", "Rotation", "Opacity" })
                                    nestedBuilder.AddEntry(field, field, nested.Parameters.GetFloat(field, field == "Opacity" ? 1 : 0).ToString(CultureInfo.InvariantCulture), "");
                                nestedBuilder.PropertyChanged += GuardPanelChange((_, e) =>
                                {
                                    if (float.TryParse(e.Value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                                    { nested.Parameters[e.Id] = value; Save(true); }
                                });
                                properties.Children.Add(nestedBuilder.Build());
                                AddChildren(nested);
                            }
                            else if (VectorClipServices.GetHandler(child) is { } childHandler)
                            {
                                var childBuilder = childHandler.CreatePropertyUI(child, true);
                                childBuilder.PropertyChanged += GuardPanelChange((_, e) => { childHandler.HandlePropertyChange(child, e); Save(); });
                                properties.Children.Add(childBuilder.Build());
                            }
                        }
                    }
                    AddChildren(group);
                }
            }
            else if (handler is not null)
            {
                var builder = handler.CreatePropertyUI(component, clip.ClipType == ClipMode.VectorCanvasClip);
                builder.PropertyChanged += GuardPanelChange((_, e) => { handler.HandlePropertyChange(component, e); Save(true); });
                properties.Children.Add(builder.Build());
            }
        }
        if (clip.ClipType == ClipMode.VectorCanvasClip)
        {
            var add = new Button { Text = Localized.VectorContentEditorView_AddShape };
            add.Clicked += async (_, _) => await RunPanelActionAsync(async () =>
            {
                var component = await VectorClipServices.PickComponent(page);
                if (component is null) return;
                components.Add(component);
                selector.ItemsSource = components.Select(c => c.Name).ToList();
                selector.SelectedIndex = components.Count - 1;
                Save();
            });
            layout.Children.Add(add);
        }
        selector.SelectedIndex = 0;
        if (components.Count > 1)
        {
            selector.SelectedIndexChanged += (_, _) => RunPanelAction(() => ShowComponent());
        }
        else
        {
            selector.IsEnabled = false;
        }
        if (!page.IsReadonly
            && clip.ClipType is ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip
            && clip.ExtraData?.ContainsKey(VectorComponentSerializer.ComponentsKey) == true
            && !clip.ExtraData.ContainsKey(VectorComponentClip.ChildrenKey))
        {
            layout.Children.Add(new Button
            {
                Text = Localized.VectorCanvasLayout_Open,
                Command = new Command(async () => await RunPanelActionAsync(async () => await page.ShowVectorCanvasComponentEditorAsync(clip)))
            });
        }
        layout.Children.Add(selector);
        ShowComponent();
        layout.Children.Add(properties);
        if (clip.ClipType == ClipMode.VectorCanvasClip)
        {
            var bindableOptions = VectorCanvasClip.GetBindableArgumentOptions(components);
            if (bindableOptions.Count > 0)
            {
                clip.ExtraData ??= new();
                var selectedIds = VectorCanvasClip.ReadBindableArgumentIds(clip.ExtraData);
                if (!clip.ExtraData.ContainsKey(VectorCanvasClip.BindableArgumentsKey))
                {
                    clip.ExtraData[VectorCanvasClip.BindableArgumentsKey] = selectedIds
                        .OrderBy(id => id, StringComparer.Ordinal).ToArray();
                }

                var componentOptions = bindableOptions.GroupBy(option => option.ComponentId).ToArray();
                var bindComponentSelector = new Picker
                {
                    Title = Localized.VectorContentEditorView_Components,
                    ItemsSource = componentOptions.Select(group =>
                    {
                        var option = group.First();
                        return string.IsNullOrWhiteSpace(option.ComponentName)
                            ? option.ComponentId.ToString("D")
                            : option.ComponentName;
                    }).ToList()
                };
                var bindableFields = new VerticalStackLayout { Spacing = 4 };

                void ShowBindableFields()
                {
                    bindableFields.Children.Clear();
                    if (bindComponentSelector.SelectedIndex < 0 || bindComponentSelector.SelectedIndex >= componentOptions.Length)
                        return;

                    int index = 0;
                    foreach (var option in componentOptions[bindComponentSelector.SelectedIndex])
                    {
                        var checkBox = new CheckBox
                        {
                            IsChecked = selectedIds.Contains(option.Id),
                            Margin = new Thickness(0),
                            HorizontalOptions = LayoutOptions.End,
                            VerticalOptions = LayoutOptions.Center,
                        };
                        var row = new Grid
                        {
                            ColumnDefinitions = new ColumnDefinitionCollection
                            {
                                new(GridLength.Star),
                                new(GridLength.Auto),
                            },
                            Padding = new Thickness(10, 2),
                            BackgroundColor = index++ % 2 == 0 ? Color.FromArgb("#20808080") : Colors.Transparent,
                        };
                        row.Add(new Label
                        {
                            Text = option.ParameterName,
                            VerticalOptions = LayoutOptions.Center,
                        });
                        row.Add(checkBox, 1);
                        checkBox.CheckedChanged += (_, e) => RunPanelAction(() =>
                        {
                            if (e.Value) selectedIds.Add(option.Id);
                            else selectedIds.Remove(option.Id);

                            clip.ExtraData[VectorCanvasClip.BindableArgumentsKey] = selectedIds
                                .OrderBy(id => id, StringComparer.Ordinal).ToArray();
                            if (clip.EffectProviders?.Values.OfType<ClipArgumentProvider>().SingleOrDefault() is { } arguments)
                            {
                                arguments.AnchorsBindingState = arguments.AnchorsBindingState
                                    .Where(binding => !binding.Key.StartsWith(VectorCanvasClip.ComponentArgumentPrefix, StringComparison.Ordinal)
                                        || selectedIds.Contains(binding.Key))
                                    .ToDictionary();
                                arguments.RestoreStaticValues(arguments.StaticValues
                                    .Where(value => !value.Key.StartsWith(VectorCanvasClip.ComponentArgumentPrefix, StringComparison.Ordinal)
                                        || selectedIds.Contains(value.Key))
                                    .ToDictionary(value => value.Key, value => value.Value));
                            }
                            changed.Invoke(this, new PropertyPanelPropertyChangedEventArgs("__REFRESH_PANEL__", clip, null));
                        });
                        bindableFields.Children.Add(row);
                    }
                }

                bindComponentSelector.SelectedIndexChanged += (_, _) => RunPanelAction(ShowBindableFields);
                bindComponentSelector.SelectedIndex = 0;
                ShowBindableFields();
                layout.Children.Add(new PropertyPanelBuilder()
                    .AddCollapsibleSection(Localized.VectorContentEditorView_BindableParameters,
                        panel => panel.AddText(new Label { Text = Localized.VectorContentEditorView_BindableParameters_Info }).AddText(new Label { Text = Localized.VectorContentEditorView_BindableParameters_Warn, TextColor = Colors.Yellow }).AddCustomChild(bindComponentSelector).AddCustomChild(bindableFields),
                        defaultExpanded: false)
                    .Build());
            }

            var remove = new Button { Text = Localized._Remove };
            remove.Clicked += (_, _) => RunPanelAction(() =>
            {
                if (selector.SelectedIndex < 0) return;
                components.RemoveAt(selector.SelectedIndex);
                selector.ItemsSource = components.Select(c => c.Name).ToList();
                selector.SelectedIndex = components.Count > 0 ? 0 : -1;
                ShowComponent(); Save();
            });
            layout.Children.Add(remove);
        }

        var exportJson = new Button { Text = Localized.VectorContentEditorView_ExportJson };
        exportJson.Clicked += async (_, _) => await RunPanelActionAsync(async () => await ExportVectorClip(clip, false));
        var import = new Button { Text = Localized.VectorContentEditorView_Import, IsVisible = clip.ClipType == ClipMode.VectorCanvasClip };
        import.Clicked += async (_, _) => await RunPanelActionAsync(async () =>
        {
            try
            {
                var path = await VectorClipServices.PickFile();
                if (path is null) return;
                components.Add(VectorClipServices.Import(path));
                selector.ItemsSource = components.Select(c => c.Name).ToList();
                selector.SelectedIndex = components.Count - 1;
                Save();
            }
            catch (Exception ex) { Log(ex, "Import vector canvas component", this); page.SetStateFail(ex.Message); }
        });
        var exportSvg = new Button { Text = Localized.VectorContentEditorView_ExportSVG };
        exportSvg.Clicked += async (_, _) => await RunPanelActionAsync(async () => await ExportVectorClip(clip, true));
        var exporting = new VerticalStackLayout
        {
            Spacing = 6,
            Children = { import, exportJson, exportSvg }
        };

        layout.Children.Add(new PropertyPanelBuilder().AddSeparator().AddCollapsibleSection(Localized.VectorContentEditorView_Export, c => c.AddCustomChild(exporting), false).Build());

        layout.Children.Add(BuildVectorAntiAliasProperties(clip, changed, true).Build());
        return layout;
    }

    private async Task ExportVectorClip(ClipElementUI clip, bool svg)
    {
        try
        {
            string content;
            if (svg)
            {
                using var instance = projectFrameCut.Render.Plugin.PluginManager.CreateClip(JsonSerializer.SerializeToElement(DraftImportAndExportHelper.ExportClipElementFromDraftPage(page, clip))) as VectorCanvasClip;
                if (instance is null) return;
                instance.ReInit(8);
                projectFrameCut.Render.Effect.EffectHelper.ResolveClipEffects(instance);
                uint frame = ((IClip)instance).TryGetRelativeFrameIndex((uint)Math.Max(0, page.CurrentFrame), null) ?? clip.relativeStartFrame;
                var source = instance.GetVectorPictureRelativeToStartPointOfSource(frame, clip.TargetWidth, clip.TargetHeight);
                var picture = clip.ClipType == ClipMode.VectorComponentClip ? new VectorPicture
                {
                    Elements = source.Elements.Select(e => (VectorCanvasElement)new VectorViewportElement(e,
                        clip.TargetWidth, clip.TargetHeight, -clip.TargetX, -clip.TargetY,
                        page.ProjectInfo.RelativeWidth, page.ProjectInfo.RelativeHeight)).ToList()
                } : source;
                content = SVGToVectorElement.ExportToSvg(picture, page.ProjectInfo.RelativeWidth, page.ProjectInfo.RelativeHeight);
            }
            else content = clip.ExtraData.ContainsKey(VectorComponentClip.ChildrenKey)
                ? JsonSerializer.Serialize(DraftImportAndExportHelper.ExportClipElementFromDraftPage(page, clip))
                : VectorComponentSerializer.Serialize(VectorComponentSerializer.Read(clip.ExtraData));
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
            string name = string.Concat(clip.DisplayName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var result = await FileSaver.Default.SaveAsync(name + (svg ? ".svg" : ".json"), stream);
            if (!result.IsSuccessful && result.Exception is not null) throw result.Exception;
        }
        catch (Exception ex) { Log(ex, $"Export vector clip {clip.Id}", this); page.SetStateFail(ex.Message); }
    }

    private PropertyPanelBuilder BuildVectorAntiAliasProperties(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler, bool preappendSperator)
    {
        string currentLabel = ReadStringValue(clip.ExtraData?.GetValueOrDefault("VectorAntiAliasMode"), "") switch
        {
            "None" => PPLocalizedResources.General_VectorClip_AAMode_None,
            "SSAA2x" => "SSAA 2x",
            "SSAA4x" => "SSAA 4x",
            "SSAA8x" => "SSAA 8x",
            _ => PPLocalizedResources.General_VectorClip_AAMode_Default
        };
        var panel = new PropertyPanelBuilder()
            .AppendWhen(preappendSperator, c => c.AddSeparator())
            .AddText(new SingleLineLabel(PPLocalizedResources.General_VectorClip, 20))
            .AddPicker("vectorAntiAliasMode", PPLocalizedResources.General_VectorClip_AAMode,
                [PPLocalizedResources.General_VectorClip_AAMode_Default, PPLocalizedResources.General_VectorClip_AAMode_None,
                    "SSAA 2x", "SSAA 4x", "SSAA 8x"], currentLabel);
        panel.PropertyChanged += GuardPanelChange((s, e) =>
        {
            clip.ExtraData ??= new();
            clip.ExtraData["VectorAntiAliasMode"] = e.Value?.ToString() switch
            {
                var t when t == PPLocalizedResources.General_VectorClip_AAMode_None => "None",
                "SSAA 2x" => "SSAA2x",
                "SSAA 4x" => "SSAA4x",
                "SSAA 8x" => "SSAA8x",
                _ => ""
            };
            handler?.Invoke(s, e);
        });
        return panel;
    }

    internal static ClipArgumentProvider? EnsureClipArgumentProvider(ClipElementUI clip, DraftPage? page,
        projectFrameCut.Render.RenderAPIBase.Project.ClipDraftDTO? dto = null)
    {
        try
        {
            dto ??= DraftImportAndExportHelper.ExportClipElementFromDraftPage(page, clip, rebuildEffects: false);
            if (dto is null) return clip.EffectProviders?.Values.OfType<ClipArgumentProvider>().SingleOrDefault();
            using var owner = PluginManager.CreateClip(JsonSerializer.SerializeToElement(dto));
            clip.EffectProviders ??= new();
            var provider = clip.EffectProviders.Values.OfType<ClipArgumentProvider>().SingleOrDefault();
            if (provider is null)
            {
                if (owner.ArgumentFields.Count == 0) return null;
                provider = new ClipArgumentProvider();
                clip.EffectProviders.Add(provider.Id, provider);
            }
            AttachClipArgumentFields(provider, owner);
            return provider;
        }
        catch (Exception ex)
        {
            Log(ex, $"Read argument fields for clip {clip.Id}", nameof(ClipInfoBuilder));
            return null;
        }
    }

    internal static void AttachClipArgumentFields(ClipArgumentProvider provider, IClip owner)
    {
        var fields = owner.ArgumentFields;
        var values = fields.Keys.ToDictionary(k => k, owner.ReadArgumentValue);
        provider.Attach(fields, key => values[key]);
        foreach (string key in fields.Keys)
            if (!provider.TryGetFieldBinding(key, out _) && owner.ReadArgumentBinding(key) is { Length: > 0 } source)
                provider.SetFieldBinding(key, source);
    }

    internal static void SyncTextStyleClipArguments(ClipElementUI clip, ITextClipStyleProvider style, bool updateValues = true)
    {
        var provider = clip.EffectProviders?.Values.OfType<ClipArgumentProvider>().SingleOrDefault();
        if (provider is null) return;
        provider.MetaData[TextClipStyles.FromKey] = style.FromPlugin;
        provider.MetaData[TextClipStyles.TypeKey] = style.TypeName;
        var descriptors = style.SettableFields;
        var previous = provider.InFields;
        bool Compatible(string key) => descriptors.TryGetValue(key[TextClipStyles.ArgumentPrefix.Length..], out var field)
            && !field.FieldType.HasFlag(EffectArgumentFieldType.InternalUseOnly)
            && (!previous.TryGetValue(key, out var old) || old.FieldType.BaseType() == field.FieldType.BaseType());
        provider.RestoreStaticValues(provider.StaticValues
            .Where(p => !p.Key.StartsWith(TextClipStyles.ArgumentPrefix, StringComparison.Ordinal) || Compatible(p.Key))
            .ToDictionary(p => p.Key, p => updateValues && p.Key.StartsWith(TextClipStyles.ArgumentPrefix, StringComparison.Ordinal)
                ? TextClipStyles.ReadValue(style, p.Key[TextClipStyles.ArgumentPrefix.Length..]) : p.Value));
        provider.AnchorsBindingState = provider.AnchorsBindingState
            .Where(p => !p.Key.StartsWith(TextClipStyles.ArgumentPrefix, StringComparison.Ordinal)
                || Compatible(p.Key) && !descriptors[p.Key[TextClipStyles.ArgumentPrefix.Length..]].FieldType.HasFlag(EffectArgumentFieldType.CannotBeDynamic))
            .ToDictionary();
        using var owner = PluginManager.CreateClip(JsonSerializer.SerializeToElement(CreateArgumentDto(clip)));
        AttachClipArgumentFields(provider, owner);
    }

    internal static void SaveClipArguments(ClipElementUI clip)
    {
        var provider = clip.EffectProviders?.Values.OfType<ClipArgumentProvider>().SingleOrDefault();
        if (provider is null || provider.InFields.Count == 0) return;
        clip.ExtraData = ApplyClipArgumentEdits(CreateArgumentDto(clip), provider);
    }

    private static projectFrameCut.Render.RenderAPIBase.Project.ClipDraftDTO CreateArgumentDto(ClipElementUI clip) => new()
    {
        Id = clip.Id,
        Name = clip.DisplayName,
        FromPlugin = clip.FromPlugin,
        TypeName = clip.TypeName,
        ClipType = clip.ClipType,
        FilePath = clip.SourcePath,
        TargetWidth = clip.TargetWidth,
        TargetHeight = clip.TargetHeight,
        TargetX = clip.TargetX,
        TargetY = clip.TargetY,
        Rotation = clip.Rotation,
        MetaData = new(clip.ExtraData),
    };

    internal static Dictionary<string, object> ApplyClipArgumentEdits(
        projectFrameCut.Render.RenderAPIBase.Project.ClipDraftDTO dto, ClipArgumentProvider provider)
    {
        using var owner = PluginManager.CreateClip(JsonSerializer.SerializeToElement(dto));
        var before = owner.ExtraData.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value));
        owner.EffectProvidersInstances = [provider];
        var fields = owner.ArgumentFields;
        var values = new Dictionary<string, object>(provider.StaticValues);
        foreach (var (key, value) in provider.StaticValues)
        {
            if (ClipArgumentHandler.DefaultFields.ContainsKey(key) || fields.GetValueOrDefault(key)?.WriteValue is null
                || fields[key].Evaluation == ClipArgumentEvaluation.Initialization) continue;
            owner.WriteArgumentValue(key, value);
            values[key] = owner.ReadArgumentValue(key);
        }
        foreach (var key in fields.Keys)
        {
            if (provider.TryGetFieldBinding(key, out var source))
                owner.WriteArgumentBinding(key, source);
            else if (owner.ReadArgumentBinding(key) is not null)
                owner.WriteArgumentBinding(key, null);
        }
        if (owner is TextClip text) text.SaveArgumentSource();
        provider.RestoreStaticValues(values);
        var data = new Dictionary<string, object>(dto.MetaData ?? []);
        foreach (var key in before.Keys.Except(owner.ExtraData.Keys)) data.Remove(key);
        foreach (var (key, value) in owner.ExtraData)
            if (!before.TryGetValue(key, out var previous) || !JsonElement.DeepEquals(previous, JsonSerializer.SerializeToElement(value)))
                data[key] = value;
        return data;
    }

}
