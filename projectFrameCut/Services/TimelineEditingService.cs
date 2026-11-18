using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.Render.Text;
using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.ApplicationAPIBase.Text;
using projectFrameCut.DraftStuff;
using projectFrameCut.Drawing.Text.Entry;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;

namespace projectFrameCut.Services;

internal static class TimelineEditingService
{
    public static ClipElementUI ReplaceClip(DraftPage page, ClipDraftDTO dto)
    {
        var element = DraftImportAndExportHelper.ConvertToElement(dto);
        UpsertClipElement(page, element);
        return element;
    }

    internal static ITextClipStyleProvider? ResolveTextStyleProvider(string styleId)
    {
        var pvd = PluginManager.LoadedPlugins.Values
            .SelectMany(c => c.TextClipStyleProvider)
            .FirstOrDefault(C => C.Key == styleId);
        return pvd.Value?.Invoke();
    }

    internal static void ApplyTextStyleFields(ITextClipStyleProvider provider, Dictionary<string, object>? fields, List<string>? resultLog = null, bool strict = false)
    {
        if (fields is null || fields.Count == 0) return;
        if (provider.SettableFields is null || provider.SettableFields.Count == 0)
        {
            if (strict) throw new ArgumentException("Text style has no settable fields.");
            return;
        }
        if (strict)
            foreach (var key in fields.Keys)
                if (!provider.SettableFields.ContainsKey(key)) throw new ArgumentException($"Unknown text style field '{key}'.");

        foreach (var kv in fields)
        {
            if (string.IsNullOrWhiteSpace(kv.Key)) continue;
            if (!provider.SettableFields.TryGetValue(kv.Key, out var fieldDef))
            {
                resultLog?.Add($"Warning: Field '{kv.Key}' not found on text style '{provider.TypeName}'. Available: {string.Join(", ", provider.SettableFields.Keys)}");
                continue;
            }

            if (provider.HandleSettableFieldsChange(fieldDef, kv.Value, out var feedback))
            {
                resultLog?.Add($"{kv.Key} = {kv.Value}");
            }
            else
            {
                if (strict) throw new ArgumentException($"Cannot set text style field '{kv.Key}': {feedback}");
                resultLog?.Add($"Warning: Failed to set field '{kv.Key}' on text style '{provider.TypeName}': {feedback}");
            }
        }
    }

    internal static TextEntry[] BuildTextEntriesWithFontFallback(ITextClipStyleProvider provider)
    {
        var entries = provider.BuildEntries();
        var textLang = TextHelper.DetectTextLanguage(provider.BasicText);
        if (textLang == TextLanguage.English) return entries;

        var fontOverride = textLang switch
        {
            TextLanguage.Chinese => Localized._LocaleId_ == "zh-TW" ? "Noto Sans TC Regular" : "Noto Sans SC Regular",
            TextLanguage.Japanese => "Noto Sans JP Regular",
            TextLanguage.Korean => "Noto Sans KR Regular",
            TextLanguage.Arabic => "HarmonyOS Sans Naskh Arabic Medium",
            _ => "Noto Sans"
        };
        return entries
            .Select(e => e.FontName == "Arial" ? e with { FontName = fontOverride } : e)
            .ToArray();
    }

    /// <summary>
    /// 同步创建并添加文本 Clip。调用方必须已在 UI 线程上。
    /// </summary>
    internal static ClipElementUI AddTextClipToPage(DraftPage page, string styleId, string text, int startPosition, int track, Dictionary<string, object>? fields = null, bool strictFields = false)
    {
        var providerItem = ResolveTextStyleProvider(styleId);
        if (providerItem is null)
        {
            throw new KeyNotFoundException($"Cannot find text style provider with id {styleId}.");
        }

        var provider = TextClipStyles.Copy(providerItem);
        provider.BasicText = text;

        ApplyTextStyleFields(provider, fields, strict: strictFields);

        var entries = BuildTextEntriesWithFontFallback(provider);

        var element = page.CreateAndAddClip(
            startX: startPosition,
            width: page.FrameToPixel(SettingsManager.GetSettingAs<uint>("Edit_DefaultInfLengthClipLength", 300, 300)),
            trackIndex: track,
            id: null,
            labelText: text,
            background: new SolidColorBrush(Colors.MediumPurple),
            resolveOverlap: true,
            relativeStart: 0,
            maxFrames: 0
        );

        element.ClipType = ClipMode.TextClip;
        element.FromPlugin = "projectFrameCut.Render.Plugins.InternalPluginBase";
        element.isInfiniteLength = true;
        element.maxFrameCount = 0;
        element.ExtraData = new();
        element.ExtraData["TextEntries"] = entries.ToList();
        element.ExtraData["TextStyleProvider_FromPlugin"] = provider.FromPlugin;
        element.ExtraData["TextStyleProvider_TypeName"] = provider.TypeName;
        TextClipStyles.Save(provider, element.ExtraData);

        return element;
    }

    internal static ITextClipStyleProvider? RestoreTextStyleProviderFromClip(ClipElementUI clip)
    {
        return TextClipStyles.Restore(clip.ExtraData);
    }

    internal static List<string> SetTextClipStyleFields(DraftPage page, Guid clipId, Dictionary<string, object> fields, bool strictFields = false)
    {
        if (!page.Clips.TryGetValue(clipId, out var clip))
        {
            throw new KeyNotFoundException($"Clip '{clipId}' not found.");
        }

        if (clip.ClipType != ClipMode.TextClip)
        {
            throw new InvalidOperationException($"Clip '{clipId}' is not a text clip.");
        }

        var provider = RestoreTextStyleProviderFromClip(clip);
        if (provider is null)
        {
            throw new InvalidOperationException($"Clip '{clipId}' does not have a restorable text style provider.");
        }

        var resultLog = new List<string>();
        ApplyTextStyleFields(provider, fields, resultLog, strict: strictFields);

        var entries = BuildTextEntriesWithFontFallback(provider);

        clip.ExtraData ??= new Dictionary<string, object>();
        clip.ExtraData["TextEntries"] = entries.ToList();
        TextClipStyles.Save(provider, clip.ExtraData);
        ClipInfoBuilder.SyncTextStyleClipArguments(clip, provider);
        clip.IsMoveable = true;
        clip.IsHorizontalResizable = provider.IsHorizontalResizable;
        clip.IsVerticalResizable = provider.IsVerticalResizable;
        clip.CanSnapWhileResizing = provider.CanSnapWhileResizing;

        return resultLog;
    }

    public static bool DeleteClip(DraftPage page, Guid clipId)
        => page.DeleteClipForService(clipId);

    private static void UpsertClipElement(DraftPage page, ClipElementUI element)
    {
        if (element.origTrack is null)
        {
            throw new InvalidOperationException("Clip must have a target track.");
        }

        if (!page.Tracks.ContainsKey(element.origTrack.Value))
        {
            page.AddATrack(element.origTrack.Value);
        }

        if (page.Clips.TryGetValue(element.Id, out var existing) && existing.origTrack is not null && page.Tracks.TryGetValue(existing.origTrack.Value, out var oldTrack))
        {
            oldTrack.Children.Remove(existing.Clip);
        }

        page.Clips[element.Id] = element;
        page.RegisterClip(element, false);
        page.AddAClip(element);
    }
}
