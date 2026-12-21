using projectFrameCut.Drawing.Text.Entry;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.Render.ClipsAndTracks.Text;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using projectFrameCut.Render.Effect;
using projectFrameCut.Shared;
using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Render.Text;

namespace projectFrameCut.Render.ClipsAndTracks
{
    public class TextClip : IVectorContentClip
    {
        [JsonIgnore]
        public bool ProcessesVectorPictureEffects => true;

        public static bool DiagMode = false;

        public required Guid Id { get; init; }
        public required string Name { get; init; }
        public uint LayerIndex { get; init; } = 0;
        public uint SubLayerIndex { get; init; }
        public uint StartFrame { get; init; }
        public uint RelativeStartFrame { get; init; }
        public uint Duration { get; set; }
        public float FrameTime { get; init; }
        public float SecondPerFrameRatio { get => 1; init { } }

        public string? filePath { get; } = null;
        public virtual ClipMode ClipType => ClipMode.TextClip;
        public string FromPlugin => projectFrameCut.Render.Plugin.InternalPluginBase.InternalPluginBaseID;

        public EffectAndMixtureJSONStructure[]? Effects { get; init; }
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }
        public IEffect[]? EffectsInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectProvider[]? EffectProvidersInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<EffectStage> SupportedStages => EffectStages.Text;
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectStagePlan? EffectStagePlan { get; set; }
        public bool NeedFilePath => false;
        public Dictionary<string, object> ExtraData { get; set; } = new();
        public bool ExtendToWholeDraft { get; set; }

        public string BindedSoundTrack { get; init; } = "";

        string? IClip.FilePath { get => null; set => throw new InvalidOperationException("Set path is not supported by this type of clip."); }

        [JsonIgnore]
        public List<TextEntry> TextEntries { get; set; } = new List<TextEntry>();

        [JsonPropertyName("TextEntries")]
        public JsonElement TextEntriesJson
        {
            get => JsonSerializer.SerializeToElement(TextEntries.Cast<object>());
            set
            {
                legacyFirstEntry = default;
                TextEntries = [];
                var entries = ReadJson(value);
                if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0) return;
                if (IsLegacyEntry(entries[0]))
                {
                    legacyFirstEntry = entries[0];
                    return;
                }

                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    try
                    {
                        if (entry.Deserialize<TextEntry>() is { } parsed) TextEntries.Add(parsed);
                    }
                    catch (JsonException ex) { Logger.Log(ex, "Read text entry", typeof(TextClip)); }
                }
            }
        }

        public string FontPath { get; set; } = string.Empty;
        private JsonElement legacyFirstEntry;
        private ITextClipStyleProvider? textStyle;
        private bool textStyleLoaded;

        [JsonIgnore]
        public virtual IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields
        {
            get
            {
                var fields = new Dictionary<string, ClipArgumentFieldDescriptor>(ClipArgumentHandler.DefaultFields);
                if (ClipType != ClipMode.TextClip || GetTextStyle() is not { } style) return fields;
                foreach (var (key, descriptor) in style.SettableFields)
                {
                    if (descriptor.FieldType.HasFlag(EffectArgumentFieldType.InternalUseOnly)) continue;
                    fields.Add(TextClipStyles.ArgumentPrefix + key, new()
                    {
                        Id = TextClipStyles.ArgumentPrefix + key, FieldType = descriptor.FieldType, TypeContract = descriptor.TypeContract,
                        DefaultValue = descriptor.DefaultValue, MinValue = descriptor.MinValue, MaxValue = descriptor.MaxValue,
                        PresetOptions = descriptor.PresetOptions, Remarks = descriptor.Remarks,
                        ReadValue = c => TextClipStyles.ReadArgumentValue(((TextClip)c).GetTextStyle()!, key),
                        WriteValue = (c, value) =>
                        {
                            var target = ((TextClip)c).GetTextStyle()!;
                            if (!target.HandleSettableFieldsChange(target.SettableFields[key], value, out var feedback))
                                throw new ArgumentException(feedback, key);
                            TextClipStyles.Save(target, c.ExtraData);
                            c.ExtraData["TextEntries"] = target.BuildEntries().ToList();
                        },
                    });
                }
                return fields;
            }
        }

        public string? ReadArgumentBinding(string id)
        {
            var argument = EffectProvidersInstances?.OfType<ClipArgumentProvider>().FirstOrDefault();
            if (argument is not null && argument.TryGetFieldBinding(id, out var binding)) return binding;
            return id.StartsWith(TextClipStyles.ArgumentPrefix, StringComparison.Ordinal)
                && GetTextStyle()?.Fields.GetValueOrDefault(id[TextClipStyles.ArgumentPrefix.Length..]) is DynamicEffectParamField field
                ? field.BoundProviderId : null;
        }

        public void WriteArgumentBinding(string id, string? source)
        {
            var arguments = EffectProvidersInstances?.OfType<ClipArgumentProvider>().FirstOrDefault()
                ?? throw new InvalidOperationException("The clip argument provider is required.");
            if (string.IsNullOrEmpty(source) || source == IEffectProvider.NoConnectionGUID.ToString()) arguments.ClearFieldBinding(id);
            else arguments.SetFieldBinding(id, source);
            if (!id.StartsWith(TextClipStyles.ArgumentPrefix, StringComparison.Ordinal) || GetTextStyle() is not { } style) return;
            string key = id[TextClipStyles.ArgumentPrefix.Length..];
            if (!style.SettableFields.TryGetValue(key, out var field)) return;
            var fallback = TextClipStyles.ReadArgumentValue(style, key);
            style.Fields[key] = arguments.TryGetFieldBinding(id, out var binding)
                ? new DynamicEffectParamField { Id = key, FieldType = field.FieldType, TypeContract = field.TypeContract,
                    BoundProviderId = binding, StaticFallbackValue = fallback }
                : new StaticEffectArgumentField(fallback, field.FieldType) { Id = key, TypeContract = field.TypeContract };
        }

        public void SaveArgumentSource()
        {
            if (GetTextStyle() is not { } style) return;
            TextClipStyles.Save(style, ExtraData);
            if (ExtraData.GetValueOrDefault(TextClipStyles.StateKey) is TextClipStyleState state)
            {
                state.Bindings.Clear();
                if (state.Fields.ContainsKey("Text")) ExtraData[TextClipStyles.TextKey] = TextClipStyles.ReadArgumentValue(style, "Text");
            }
        }

        private ITextClipStyleProvider? GetTextStyle()
        {
            if (textStyleLoaded) return textStyle;
            try { textStyle = TextClipStyles.Restore(ExtraData); }
            catch (Exception ex) { Logger.Log(ex, $"Restore text style for clip {Id}", typeof(TextClip)); }
            textStyleLoaded = true;
            return textStyle;
        }

        public virtual IClip HandleArguments(IReadOnlyDictionary<string, object> arguments)
        {
            var copy = (TextClip)ClipArgumentHandler.Handle(this,
                arguments.Where(p => !p.Key.StartsWith(TextClipStyles.ArgumentPrefix, StringComparison.Ordinal)).ToDictionary());
            if (GetTextStyle() is not { } style || ClipType != ClipMode.TextClip) return copy;
            copy.textStyle = TextClipStyles.Copy(style);
            copy.textStyleLoaded = true;
            foreach (var (key, value) in arguments.Where(p => p.Key.StartsWith(TextClipStyles.ArgumentPrefix, StringComparison.Ordinal)))
            {
                string id = key[TextClipStyles.ArgumentPrefix.Length..];
                var descriptor = copy.textStyle.SettableFields[id];
                if (!copy.textStyle.HandleSettableFieldsChange(descriptor, value, out _))
                    copy.textStyle.Fields[id] = new StaticEffectArgumentField(TextClipStyles.ReadArgumentValue(style, id), descriptor.FieldType) { Id = id };
            }
            if (copy.textStyle.LayoutMode != TextClipLayoutMode.FillClip)
            {
                using var clipScope = ValueProviderFrameContext.PushClip(copy);
                var rect = copy.textStyle.GetViewRect(Math.Max(1, copy.TargetWidth), Math.Max(1, copy.TargetHeight));
                copy.TargetWidth = Math.Max(1, rect.TargetWidth);
                copy.TargetHeight = Math.Max(1, rect.TargetHeight);
            }
            return copy;
        }

        private const int MaxTextFrameCacheEntries = 1024;
        private readonly Lock textFrameCacheLock = new();
        private readonly Dictionary<long, IPicture> textFrameCache = new();

        /// <summary>
        /// Build a <see cref="VectorPicture"/> for the given target dimensions.
        /// The clip is laid out against its own bounding box
        /// (<see cref="TargetWidth"/> × <see cref="TargetHeight"/>) — when those
        /// are unset the requested target dims are used.
        /// </summary>
        public VectorPicture GetVectorPictureRelativeToStartPointOfSource(uint frameIndex, int targetWidth, int targetHeight)
        {
            using var context = ValueProviderFrameContext.PushFrame(VectorPictureEffectProcessing.GetTargetFrame(this, frameIndex),
                Duration <= 1 ? 0 : Math.Clamp(frameIndex / (float)(Duration - 1), 0, 1));
            return LayoutEntries(ResolveTextEntriesForRender(frameIndex), frameIndex, targetWidth, targetHeight);
        }

        private VectorPicture LayoutEntries(IReadOnlyList<TextEntry> entriesToRender, uint frameIndex, int targetWidth, int targetHeight)
        {
            if (entriesToRender.Count == 0)
                return VectorPictureEffectProcessing.Process(this, new VectorPicture(), frameIndex, width: targetWidth, height: targetHeight);

            // The layout canvas is the clip's own bounding box. This way the
            // pixel values stored in each TextEntry (FontSize, X, Y, WrappingWidth, ...)
            // map directly to pixels inside the clip box, regardless of the
            // final raster target dimensions.
            float canvasW = TargetWidth > 0 ? TargetWidth : targetWidth;
            float canvasH = TargetHeight > 0 ? TargetHeight : targetHeight;
            if (canvasW <= 0) canvasW = targetWidth;
            if (canvasH <= 0) canvasH = targetHeight;
            if (canvasW <= 0) canvasW = 1f;
            if (canvasH <= 0) canvasH = 1f;

            var ctx = TextLayoutContext.FromCanvas(canvasW, canvasH);
            return VectorPictureEffectProcessing.Process(this,
                TextLayoutPipeline.LayoutForRender(entriesToRender, ctx, targetWidth, targetHeight), frameIndex, width: targetWidth, height: targetHeight);
        }

        public IPicture GetFrameRelativeToStartPointOfSource(uint frameIndex, int targetWidth, int targetHeight, IPicture.PicturePixelMode targetPPB)
        {
            using var context = ValueProviderFrameContext.PushFrame(ClipValueFrameContext.Current?.FrameIndex ?? (ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) is float current ? (uint)current : StartFrame + frameIndex),
                Duration <= 1 ? 0 : Math.Clamp(frameIndex / (float)(Duration - 1), 0, 1));
            var rawEntries = ResolveTextEntriesForRender(frameIndex);
            long cacheKey = BuildFrameCacheKey(targetWidth, targetHeight, targetPPB, rawEntries);
            bool cacheable = !PreviewSourceFrameContext.ReadingRaw && !(EffectsInstances ?? []).Any(e => e.Enabled && e is IVectorPictureEffect);

            if (cacheable && TryGetFrameFromCache(cacheKey, out var cachedFrame))
            {
                if (cachedFrame.BitPerPixel != targetPPB)
                    return cachedFrame.ToBitPerPixel(targetPPB);
                return cachedFrame;
            }

            var vectorCanvas = LayoutEntries(rawEntries, frameIndex, targetWidth, targetHeight);

            var sourcePicture = IVectorContentClip.GlobalDefaultRasterizer.Convert(vectorCanvas, targetWidth, targetHeight, transparentBackground: true, aaMode: ClipAntiAliasMode ?? IVectorContentClip.GlobalDefaultAntiAliasMode);
            sourcePicture.ProcessStack = new List<PictureProcessStack>
            {
                new PictureProcessStack
                {
                    OperationDisplayName = "TextClip Render",
                    Operator = typeof(TextClip),
                    ProcessingFuncStackTrace = new System.Diagnostics.StackTrace(true),
                    Properties = new Dictionary<string, object>
                    {
                        { "TextEntriesHash", cacheKey },
                        { "FontPath", FontPath }
                    }
                }
            };
            var resultPicture = sourcePicture.BitPerPixel != targetPPB
                ? sourcePicture.ToBitPerPixel(targetPPB)
                : sourcePicture;
            if (!ReferenceEquals(sourcePicture, resultPicture)) sourcePicture.Dispose();
            resultPicture.CanBeDisposed = true;
            if (!cacheable) return resultPicture;
            try { return CacheRenderedFrame(cacheKey, resultPicture); }
            finally { resultPicture.Dispose(); }
        }

        public TextClip()
        {
           EffectHelper.ResolveClipEffects(this);
        }

        public virtual void ReInit(IPicture.PicturePixelMode targetPPB)
        {
            ClipInitializationFailure.Clear(this);
            textStyle = null;
            textStyleLoaded = false;
            ClearFrameCache();
            InitializeTextEntries();
            if (!string.IsNullOrWhiteSpace(FontPath))
                TextClipFontRegistry.AddFont(FontPath);
           EffectHelper.ResolveClipEffects(this);
        }

        internal void InitializeTextEntries()
        {
            if (ClipType != ClipMode.TextClip) return;
            if (MigrateLegacyTextEntries(ExtraData ??= new(), legacyFirstEntry) is { } migrated)
            {
                TextEntries = migrated;
                textStyleLoaded = false;
            }
            legacyFirstEntry = default;
        }

        public static void MigrateLegacyTextEntries(Dictionary<string, object> data) =>
            MigrateLegacyTextEntries(data, default);

        private static List<TextEntry>? MigrateLegacyTextEntries(Dictionary<string, object> data, JsonElement serializedFirstEntry)
        {
            const string oldProvider = "OldTextClipEntry";
            var rawEntries = data.GetValueOrDefault("TextEntries");
            var rawState = data.GetValueOrDefault(TextClipStyles.StateKey);
            var state = rawState is TextClipStyleState ? default : ReadJson(rawState);
            string? type = (rawState as TextClipStyleState)?.TypeName
                ?? ReadEntryValue(state, "TypeName")
                ?? data.GetValueOrDefault(TextClipStyles.TypeKey)?.ToString();
            bool oldStyle = type == oldProvider;
            var first = rawEntries is IReadOnlyList<TextEntry> && !oldStyle ? default : FirstEntry(rawEntries);
            if (!oldStyle && !IsLegacyEntry(first) && !IsLegacyEntry(serializedFirstEntry)) return null;

            if (!oldStyle && !string.IsNullOrWhiteSpace(type))
            {
                if (IsLegacyEntry(first)) data.Remove("TextEntries");
                return null;
            }

            if (oldStyle)
            {
                object? stored = null;
                if (rawState is TextClipStyleState typedState)
                    stored = typedState.MetaData.GetValueOrDefault("TextEntriesJson");
                else if (state.ValueKind == JsonValueKind.Object && state.TryGetProperty("MetaData", out var metadata))
                    stored = ReadEntryValue(metadata, "TextEntriesJson");

                stored ??= ReadEntryValue(ReadJson(data.GetValueOrDefault(TextClipStyles.MetaDataKey)), "TextEntriesJson")
                    ?? ReadEntryValue(ReadJson(data.GetValueOrDefault(TextClipStyles.ParametersKey)), "TextEntriesJson");
                var storedFirst = FirstEntry(stored);
                if (storedFirst.ValueKind == JsonValueKind.Object) first = storedFirst;
            }
            if (first.ValueKind != JsonValueKind.Object) first = serializedFirstEntry;

            var style = new BasicTextStyleProvider
            {
                BasicText = ReadEntryValue(first, "text", "Text") ?? string.Empty
            };
            var fields = style.GetParameters();
            if (ReadEntryValue(first, "fontFamily", "FontName") is { Length: > 0 } family)
                fields["FontFamily"] = family;
            if (float.TryParse(ReadEntryValue(first, "fontSize", "FontSize"), NumberStyles.Float, CultureInfo.InvariantCulture, out float size)
                && float.IsFinite(size) && size >= 1)
                fields["FontSize"] = size.ToString(CultureInfo.InvariantCulture);
            if (Enum.TryParse<ClipFontStyle>(ReadEntryValue(first, "fontStyle", "FontStyle"), true, out var fontStyle)
                && Enum.IsDefined(fontStyle))
                fields["FontStyle"] = fontStyle.ToString();

            var entries = style.BuildEntries().ToList();
            TextClipStyles.Save(style, data);
            data["TextEntries"] = entries;
            return entries;
        }

        private static bool IsLegacyEntry(JsonElement entry) =>
            entry.ValueKind == JsonValueKind.Object
            && !entry.TryGetProperty("FontName", out _)
            && (entry.TryGetProperty("text", out _) || entry.TryGetProperty("fontFamily", out _) || entry.TryGetProperty("fontSize", out _));

        private static string? ReadEntryValue(JsonElement entry, string key, string? alternateKey = null) =>
            entry.ValueKind == JsonValueKind.Object
            && (entry.TryGetProperty(key, out var value) || alternateKey is not null && entry.TryGetProperty(alternateKey, out value))
            && value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;

        private static JsonElement FirstEntry(object? raw)
        {
            var json = ReadJson(raw);
            return json.ValueKind == JsonValueKind.Array && json.GetArrayLength() > 0 ? json[0] : default;
        }

        private static JsonElement ReadJson(object? raw)
        {
            if (raw is JsonElement { ValueKind: JsonValueKind.String } text) raw = text.GetString();
            try
            {
                return raw switch
                {
                    null => default,
                    JsonElement json => json,
                    string json when !string.IsNullOrWhiteSpace(json) => JsonSerializer.Deserialize<JsonElement>(json),
                    string => default,
                    _ => JsonSerializer.SerializeToElement(raw)
                };
            }
            catch (JsonException ex)
            {
                Logger.Log(ex, "Read saved text clip data", typeof(TextClip));
                return default;
            }
        }

        public void Dispose()
        {
            projectFrameCut.Render.Effect.EffectHelper.ReleaseClipEffects(this);
            ClearFrameCache();
        }

        public uint? GetClipLength() => Duration;

        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public int TargetX { get; set; }
        public int TargetY { get; set; }
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get => 0; set { if (value != 0) Log("Cannot modify StartingX for a TextClip.", "warn"); } }
        public int StartingY { get => 0; set { if (value != 0) Log("Cannot modify StartingY for a TextClip.", "warn"); } }
        public ISpeedVarianceProvider? SpeedVarianceProviderInstance { get; set; }
        public IMixture? MixtureInstance { get; set; }
        public AntiAliasMode? ClipAntiAliasMode { get; set; }
        public ISourceReplacementEffect? AlternativeSource { get; set; }

        public static void GetFont(bool force = false) => TextClipFontRegistry.Initialize();

        /// <summary>
        /// Build a stable hash for the frame cache from the rendering parameters
        /// and a structural fingerprint of the entries. Avoids serialising the
        /// entire TextEntry payload to JSON for every cache lookup.
        /// </summary>
        private long BuildFrameCacheKey(int targetWidth, int targetHeight, IPicture.PicturePixelMode targetPPB, IReadOnlyList<TextEntry> entries)
        {
            var hash = new HashCode();
            hash.Add(targetWidth);
            hash.Add(targetHeight);
            hash.Add(targetPPB.Value);
            hash.Add(FontPath);
            hash.Add(ClipAntiAliasMode ?? IVectorContentClip.GlobalDefaultAntiAliasMode);
            hash.Add(TargetWidth);
            hash.Add(TargetHeight);
            foreach (var e in entries)
            {
                if (e is null) { hash.Add(0); continue; }
                hash.Add(e.Text ?? string.Empty);
                hash.Add(e.FontName ?? string.Empty);
                hash.Add(e.FontStyle ?? string.Empty);
                hash.Add(e.FontSize);
                hash.Add(e.X);
                hash.Add(e.Y);
                hash.Add(e.Rotation);
                hash.Add(e.FillR); hash.Add(e.FillG); hash.Add(e.FillB); hash.Add((float)e.FillA);
                hash.Add(e.StrokeR); hash.Add(e.StrokeG); hash.Add(e.StrokeB); hash.Add((float)e.StrokeA);
                hash.Add(e.StrokeThickness);
                hash.Add(e.CharacterSpacing);
                hash.Add(e.WordSpacing);
                hash.Add(e.LineSpacing);
                hash.Add((int)e.Alignment);
                hash.Add((int)e.Decoration);
                hash.Add((int)e.FlowDirection);
                hash.Add(e.GetWrappingWidth() ?? float.NaN);
                hash.Add((int)e.GetVerticalAlignment());
                hash.Add((int)e.GetLayoutMode());
                hash.Add(e.GetFixedHeightValue() ?? float.NaN);
                hash.Add(e.GetUseVerticalLayout());
                hash.Add(e.GetKeepNonCJKTextAsHorizontal());
                foreach (var font in e.FallbackFonts) hash.Add(font);
                foreach (var axis in e.VariationAxes.OrderBy(a => a.Key))
                {
                    hash.Add(axis.Key);
                    hash.Add(axis.Value);
                }
                if (e is RichTextEntry rich)
                    foreach (var range in rich.StyledRanges)
                    {
                        hash.Add(range.Start);
                        hash.Add(range.Length);
                        hash.Add(range.Style.FontName);
                        hash.Add(range.Style.FontStyle);
                        hash.Add(range.Style.FontSize);
                        hash.Add(range.Style.FillR); hash.Add(range.Style.FillG); hash.Add(range.Style.FillB); hash.Add(range.Style.FillA);
                        hash.Add(range.Style.StrokeR); hash.Add(range.Style.StrokeG); hash.Add(range.Style.StrokeB); hash.Add(range.Style.StrokeA);
                        hash.Add(range.Style.StrokeThickness);
                        hash.Add(range.Style.CharacterSpacing); hash.Add(range.Style.WordSpacing); hash.Add(range.Style.LineSpacing);
                        hash.Add(range.Style.Alignment); hash.Add(range.Style.Decoration);
                        foreach (var font in range.Style.FallbackFonts ?? []) hash.Add(font);
                        foreach (var axis in (range.Style.VariationAxes ?? []).OrderBy(a => a.Key))
                        {
                            hash.Add(axis.Key);
                            hash.Add(axis.Value);
                        }
                    }
            }
            return hash.ToHashCode();
        }

        private bool TryGetFrameFromCache(long cacheKey, out IPicture picture)
        {
            lock (textFrameCacheLock)
            {
                if (textFrameCache.TryGetValue(cacheKey, out var cachedFrame))
                {
                    if (!cachedFrame.Disposed)
                    {
                        picture = EffectPictureProcessing.Copy(cachedFrame);
                        return true;
                    }
                    textFrameCache.Remove(cacheKey);
                    try { cachedFrame.Dispose(force: false); } catch { }
                }
            }
            picture = null!;
            return false;
        }

        private IPicture CacheRenderedFrame(long cacheKey, IPicture picture)
        {
            lock (textFrameCacheLock)
            {
                if (textFrameCache.TryGetValue(cacheKey, out var existing))
                {
                    if (!existing.Disposed) return EffectPictureProcessing.Copy(existing);
                    textFrameCache.Remove(cacheKey);
                    try { existing.Dispose(); } catch { }
                }
                if (textFrameCache.Count >= MaxTextFrameCacheEntries) ClearFrameCacheUnsafe();
                var snapshot = EffectPictureProcessing.Copy(picture);
                textFrameCache[cacheKey] = snapshot;
                return EffectPictureProcessing.Copy(snapshot);
            }
        }

        private void ClearFrameCache()
        {
            lock (textFrameCacheLock)
            {
                ClearFrameCacheUnsafe();
            }
        }

        private void ClearFrameCacheUnsafe()
        {
            foreach (var frame in textFrameCache.Values)
            {
                try { frame.Dispose(force: false); } catch { }
            }
            textFrameCache.Clear();
        }

        private IReadOnlyList<TextEntry> ResolveTextEntriesForRender(uint targetFrame)
        {
            using var clipScope = ValueProviderFrameContext.PushClip(this);
            var raw = GetRawEntries(targetFrame);
            if (PreviewSourceFrameContext.ReadingRaw) return raw;
            uint frame = VectorPictureEffectProcessing.GetTargetFrame(this, targetFrame);
            foreach (var item in (EffectsInstances ?? []).Where(e => e.Enabled && (e is ITextEffect or IContinuousTextEffect)).OrderBy(e => e.Index))
            {
                if (item is ITextEffect textEffect)
                {
                    raw = textEffect.Process(raw.ToArray());
                }
                else if (item is IContinuousTextEffect cte)
                {
                    if (cte.IsScoped)
                    {
                        if (frame < cte.StartPoint || frame >= cte.EndPoint)
                            continue;
                    }
                    raw = cte.Process(raw.ToArray(), cte.IsScoped
                        ? (float)EffectHelper.GetContinuesEffectProgress(frame, cte.StartPoint, cte.EndPoint)
                        : Duration <= 1 ? 0 : Math.Clamp(targetFrame / (float)(Duration - 1), 0, 1));
                }
            }
            EffectStagePlan?.Complete(this, EffectStage.Text, frame);
            return raw;
        }

        protected virtual IReadOnlyList<TextEntry> GetRawEntries(uint frameIndex)
        {
            if (GetTextStyle() is { } style) return style.BuildEntries();
            if (ExtraData?.TryGetValue("TextEntries", out var rawEntries) == true)
            {
                if (rawEntries is List<TextEntry> { Count: > 0 } list) return list;

                try
                {
                    var json = ReadJson(rawEntries);
                    if (json.ValueKind == JsonValueKind.Array && json.Deserialize<List<TextEntry>>() is { Count: > 0 } parsed)
                    {
                        ExtraData["TextEntries"] = parsed;
                        return parsed;
                    }
                }
                catch (JsonException ex) { Logger.Log(ex, "Read saved text entries", typeof(TextClip)); }
            }

            return TextEntries;
        }
    }

    public class ImmutableContentTextClip : TextClip, IImmutableVectorContentClip
    {
        public bool IsFrameIndependent => true;

        public VectorPicture GetVectorPicture(int requiredWidth, int requiredHeight)
            => base.GetVectorPictureRelativeToStartPointOfSource(0U, requiredWidth, requiredHeight);
    }
}
