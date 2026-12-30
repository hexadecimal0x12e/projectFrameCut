using projectFrameCut.ApplicationAPIBase.Interaction;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.InteractableEditor;

internal readonly record struct EditorViewportState(
    double Scale,
    double TranslationX,
    double TranslationY,
    bool OverviewDismissed = false,
    ImageSource? OverviewImageSource = null);

internal interface IAndroidViewportGestureTarget
{
    void BeginAndroidViewportGesture(Point focalPoint);
    void UpdateAndroidViewportGesture(double scale, Point focalPoint);
    void EndAndroidViewportGesture();
}

/// <summary>
/// Common contract shared by the MAUI <see cref="LightweightInteractableEditor"/>
/// and the platform-native <see cref="NativeLightweightInteractableEditor"/>.
/// </summary>
public interface ILightweightInteractableEditor : IInteractableEditor
{
    bool UseCheckerboardBackground { get; set; }
    bool AllowClipOutOfBounds { get; set; }
    void PrepareFrameLayout(uint frame, IReadOnlyList<IClip>? clips, bool reusePrepared = false);
    bool ApplyPreparedPreviews(IReadOnlyList<PreparedPreview> previews, uint frame);
}

/// <summary>
/// Reads the <see cref="UseNativeViewSettingKey"/> switch once when creating a preview host,
/// avoiding per-frame branching during playback.
/// </summary>
public static class LightweightInteractableEditorFactory
{
    public const string UseNativeViewSettingKey = "Edit_UseNativeLightweightView";

    private static bool? s_useNativeViewOverride;

    public static bool? UseNativeViewOverride
    {
        get => s_useNativeViewOverride;
        set => s_useNativeViewOverride = value;
    }

    public static bool IsNativeViewEnabled()
    {
        if (s_useNativeViewOverride.HasValue)
            return s_useNativeViewOverride.Value;

        try
        {
            return SettingsManager.IsBoolSettingTrue(UseNativeViewSettingKey);
        }
        catch
        {
            return false;
        }
    }

    public static ILightweightInteractableEditor Create()
        => Create(IsNativeViewEnabled());

    public static ILightweightInteractableEditor Create(bool useNativeView)
        => useNativeView
            ? new NativeLightweightInteractableEditor()
            : new LightweightInteractableEditor();

    public static BindableProperty GetAllowClipOutOfBoundsProperty(ILightweightInteractableEditor editor)
        => editor is NativeLightweightInteractableEditor
            ? NativeLightweightInteractableEditor.AllowClipOutOfBoundsProperty
            : LightweightInteractableEditor.AllowClipOutOfBoundsProperty;
}

internal static class LightweightPreviewLayoutHelper
{
    public static Rect GetRenderRect(double canvasWidth, double canvasHeight, double videoWidth, double videoHeight)
    {
        var scale = Math.Min(canvasWidth / videoWidth, canvasHeight / videoHeight);
        var width = videoWidth * scale;
        var height = videoHeight * scale;
        return new Rect((canvasWidth - width) / 2, (canvasHeight - height) / 2, width, height);
    }

    public static Dictionary<Guid, Rect> BuildFrameLayouts(
        uint frame,
        IReadOnlyList<IClip>? clips,
        double videoWidth,
        double videoHeight)
    {
        var layouts = new Dictionary<Guid, Rect>();
        if (clips is not null)
        {
            foreach (var clip in clips)
            {
                if (clip.ClipType is ClipMode.AudioClip or ClipMode.MarkingClip || !clip.ContainsFrame(frame)) continue;
                layouts[clip.Id] = ResolveClipRect(ClipArgumentBinding.InitializeFrame(clip, frame), frame, videoWidth, videoHeight);
            }
        }
        return layouts;
    }

    public static Rect ResolveClipRect(IClip clip, uint frame, double videoWidth, double videoHeight)
    {
        double x = clip.TargetX;
        double y = clip.TargetY;
        double w = clip.TargetWidth > 0 ? clip.TargetWidth : videoWidth;
        double h = clip.TargetHeight > 0 ? clip.TargetHeight : videoHeight;
        float rotation = clip.Rotation;
        ApplyPositionProviders(clip, frame, videoWidth, videoHeight, ref x, ref y, ref w, ref h, ref rotation);
        (x, y, w, h) = VideoClipRotation.GetBounds(rotation, x, y, w, h);
        return new Rect(x, y, w, h);
    }

    public static Rect ComputeItemBounds(
        Guid id,
        IClip? source,
        Rect renderRect,
        double videoWidth,
        double videoHeight,
        uint currentFrame,
        IReadOnlyDictionary<Guid, IInteractableElement> elements,
        Rect? preparedRect = null)
    {
        double x = 0;
        double y = 0;
        double w = videoWidth;
        double h = videoHeight;

        if (source is not null)
        {
            var rect = preparedRect ?? ResolveClipRect(source, currentFrame, videoWidth, videoHeight);
            (x, y, w, h) = (rect.X, rect.Y, rect.Width, rect.Height);
        }
        else if (elements.TryGetValue(id, out var element))
        {
            var rect = element.LogicalRect;
            x = rect.X;
            y = rect.Y;
            w = rect.Width;
            h = rect.Height;
            if (element is ClipElementUIInteractableAdapter adapter)
                (x, y, w, h) = VideoClipRotation.GetBounds(adapter.Source.Rotation, x, y, w, h);
        }

        var scale = renderRect.Width / videoWidth;
        return new Rect(
            renderRect.X + x * scale,
            renderRect.Y + y * scale,
            Math.Max(0, w * scale),
            Math.Max(0, h * scale));
    }

    private static void ApplyPositionProviders(
        IClip clip,
        uint frame,
        double videoWidth,
        double videoHeight,
        ref double x,
        ref double y,
        ref double w,
        ref double h,
        ref float rotation)
    {
        if (clip.EffectsInstances is null) return;

        foreach (var effect in clip.EffectsInstances.Where(e => e.Enabled).OrderBy(e => e.Index))
        {
            ClipPositionTuple position;
            if (effect is IContinuousClipPositionProvider continuous)
            {
                position = continuous.GetPosition(clip, frame, (int)videoWidth, (int)videoHeight);
            }
            else if (effect is IClipPositionProvider provider)
            {
                position = provider.GetPosition(clip, (int)videoWidth, (int)videoHeight);
            }
            else
            {
                continue;
            }

            if (position.IsDelta)
            {
                x += position.TargetX;
                y += position.TargetY;
                w += position.TargetWidth;
                h += position.TargetHeight;
                rotation += position.Rotation;
            }
            else
            {
                x = position.TargetX;
                y = position.TargetY;
                if (position.TargetWidth > 0) w = position.TargetWidth;
                if (position.TargetHeight > 0) h = position.TargetHeight;
                rotation = position.Rotation;
            }
        }
    }
}
