using projectFrameCut.Render.Effect;
using projectFrameCut.Render.ProjectReferences;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System.Text.Json;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Editing;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Render.VectorContent;
using projectFrameCut.Render.VectorContent.Components;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class EditingEffectRuntime : IProjectEditingRuntime
{
    public string SerializeComponents(IReadOnlyList<IVectorComponent> components) => VectorComponentSerializer.Serialize(components);

    public IVectorComponent CreateVectorComponent(string pluginId, JsonElement element)
    {
        if (!PluginManager.LoadedPlugins.TryGetValue(pluginId, out var loadedPlugin))
            throw new KeyNotFoundException($"Plugin '{pluginId}' is not loaded.");
        return loadedPlugin.VectComponentCreator(element);
    }

    public IReadOnlyList<IVectorComponent> ReadComponents(string json)
    {
        if (!Ensured()) throw new InvalidOperationException("The vector component runtime is unavailable.");
        return VectorComponentSerializer.Read(new() { [VectorComponentSerializer.ComponentsKey] = json });
    }

    public IVectorComponent CreateVectorGroup(string name, float x, float y, float width, float height)
    {
        var group = new ComponentGroup { Name = name };
        group.SetInitialBounds(x, y, width, height);
        group.Parameters["RelativeX"] = x;
        group.Parameters["RelativeY"] = y;
        group.Parameters["Width"] = width;
        group.Parameters["Height"] = height;
        return group;
    }

    public VectorBounds MeasureBounds(ClipDraftDTO clip, IReadOnlyList<IVectorComponent> list, int canvasWidth, int canvasHeight)
    {
        using var grouped = clip.MetaData!.ContainsKey(VectorComponentClip.ChildrenKey)
            ? PluginManager.CreateClip(JsonSerializer.SerializeToElement(clip)) as VectorComponentClip : null;
        grouped?.ReInit(8);
        IVectorComponent At(float progress)
        {
            if (grouped is null)
            {
                var component = list.Count == 1 ? list[0] : new EvaluatedVectorComponent(list.SelectMany(c => c.ComputeAll()));
                return clip.MetaData!.ContainsKey(VectorComponentClip.TransformsKey)
                    ? new EvaluatedVectorComponent(VectorComponentClip.ApplyInheritedTransforms(clip.MetaData!, component.ComputeAll())) : component;
            }
            var viewport = grouped.ReadViewport();
            uint frame = (uint)Math.Round(progress * Math.Max(0, VectorComponentClip.ReadNumber(clip.MetaData!, VectorComponentClip.SourceLengthKey, clip.Duration) - 1));
            return new EvaluatedVectorComponent(grouped.GetVectorPictureRelativeToStartPointOfSource(frame, viewport[2], viewport[3]).Elements
                .Select(e => (VectorCanvasElement)new VectorViewportElement(e, viewport[2], viewport[3], -viewport[0], -viewport[1], canvasWidth, canvasHeight)));
        }
        var wrapper = new VectorComponentWrapperClip(At(0), canvasWidth, canvasHeight);
        int x = wrapper.TargetX, y = wrapper.TargetY, width = wrapper.TargetWidth, height = wrapper.TargetHeight;
        uint length = Math.Max(1, (uint)VectorComponentClip.ReadNumber(clip.MetaData!, VectorComponentClip.SourceLengthKey, clip.Duration));
        var times = Enumerable.Range(1, grouped is null ? 0 : 32).Select(i => i / 32f);
        if (grouped is not null)
            times = times.Concat(grouped.Children.SelectMany(c => new[] { c.StartFrame / (float)length, Math.Min(1, (c.StartFrame + c.Duration - 1) / (float)length) }));
        foreach (var time in times)
        {
            ClipPositionTuple rect;
            if (grouped is not null || clip.MetaData!.ContainsKey(VectorComponentClip.TransformsKey))
            {
                var animated = new VectorComponentWrapperClip(At(time), canvasWidth, canvasHeight);
                rect = new ClipPositionTuple(animated.TargetX, animated.TargetY, animated.TargetWidth, animated.TargetHeight, false);
            }
            else if (!wrapper.TryComputeFrameBounds(out rect)) continue;
            int right = Math.Max(x + width, rect.TargetX + rect.TargetWidth), bottom = Math.Max(y + height, rect.TargetY + rect.TargetHeight);
            x = Math.Min(x, rect.TargetX); y = Math.Min(y, rect.TargetY);
            width = right - x; height = bottom - y;
        }
        return new(x, y, width, height);
    }

    public IReadOnlyList<ClipDraftDTO> ExpandVectorGroup(ClipDraftDTO parent, ProjectJSONStructure project)
    {
        if (parent.ClipType != ClipMode.VectorComponentClip) throw new ArgumentException("Clip is not a vector group.");
        var group = VectorComponentSerializer.Read(parent.MetaData!).OfType<ComponentGroup>().FirstOrDefault();
        if (group is null) throw new ArgumentException("Clip is not a vector group.");
        List<ClipDraftDTO> children = [];
        bool timedGroup = parent.MetaData!.TryGetValue(VectorComponentClip.ChildrenKey, out var raw);
        if (timedGroup)
            children = JsonSerializer.Deserialize<List<ClipDraftDTO>>(raw!.ToString()!) ?? [];
        if (timedGroup && (parent.RelativeStartFrame > 0 || parent.Duration < VectorComponentClip.ReadNumber(parent.MetaData!, VectorComponentClip.SourceLengthKey, parent.Duration)))
        {
            var visible = new List<ClipDraftDTO>();
            foreach (var child in children)
            {
                uint first = Math.Max(child.StartFrame, parent.RelativeStartFrame);
                var speed = ResolveSpeed(child);
                using var speedLifetime = speed as IDisposable;
                uint? available = TimelineEditing.AvailableSourceLength(child, project.TargetFrameRate);
                uint duration = ClipTiming.EffectiveDuration(child.Duration, speed, available);
                uint end = checked((uint)Math.Min((ulong)child.StartFrame + duration, (ulong)parent.RelativeStartFrame + parent.Duration));
                if (end <= first) continue;
                if (speed is IDirectSpeedVarianceProvider and not ReverseSpeedVarianceProvider)
                    throw new NotSupportedException("Custom speed curves cannot be trimmed by source position when ungrouping.");
                uint sourceStart = checked(child.RelativeStartFrame + ClipTiming.SourceOffset(first - child.StartFrame, child.Duration, speed, duration, available));
                uint sourceEnd = checked(child.RelativeStartFrame + ClipTiming.SourceOffset(end - 1 - child.StartFrame, child.Duration, speed, duration, available) + 1);
                if (speed is ReverseSpeedVarianceProvider) (sourceStart, sourceEnd) = (sourceEnd - 1, checked(sourceStart + 1));
                var node = JsonSerializer.SerializeToNode(child)!;
                node["StartFrame"] = first - parent.RelativeStartFrame;
                node["RelativeStartFrame"] = sourceStart;
                node["Duration"] = Math.Max(1u, sourceEnd - sourceStart);
                visible.Add(node.Deserialize<ClipDraftDTO>()!);
            }
            children = visible;
        }
        var viewport = parent.MetaData!.TryGetValue(VectorClipEditing.ViewportKey, out var bounds)
            ? JsonSerializer.Deserialize<int[]>(JsonSerializer.Serialize(bounds))! : new[] { 0, 0, project.RelativeWidth, project.RelativeHeight };
        float sx = parent.TargetWidth / (float)Math.Max(1, viewport[2]);
        float sy = parent.TargetHeight / (float)Math.Max(1, viewport[3]);
        if (!timedGroup)
        {
            foreach (var child in group.Children)
            {
                var source = VectorComponentSerializer.Clone(child);
                var wrapper = new VectorComponentWrapperClip(source) { ParentCanvasWidth = project.RelativeWidth, ParentCanvasHeight = project.RelativeHeight };
                wrapper.SyncFromDefinition();
                children.Add(new ClipDraftDTO
                {
                    Id = Guid.NewGuid(), FromPlugin = parent.FromPlugin, ClipType = ClipMode.VectorComponentClip,
                    TypeName = nameof(VectorComponentClip), Name = source.Name, LayerIndex = parent.LayerIndex,
                    RelativeStartFrame = parent.RelativeStartFrame, Duration = parent.Duration, FrameTime = parent.FrameTime,
                    TargetX = wrapper.TargetX, TargetY = wrapper.TargetY, TargetWidth = wrapper.TargetWidth, TargetHeight = wrapper.TargetHeight,
                    MetaData = new Dictionary<string, object>
                    {
                        [VectorComponentSerializer.ComponentsKey] = VectorComponentSerializer.Serialize([source]),
                        [VectorClipEditing.ViewportKey] = new[] { wrapper.TargetX, wrapper.TargetY, wrapper.TargetWidth, wrapper.TargetHeight },
                        [VectorClipEditing.CanvasWidthKey] = project.RelativeWidth,
                        [VectorClipEditing.CanvasHeightKey] = project.RelativeHeight,
                        [VectorComponentClip.SourceLengthKey] = parent.MetaData!.GetValueOrDefault(VectorComponentClip.SourceLengthKey, parent.Duration)
                    }
                });
            }
        }
        if (!timedGroup)
        {
            var transform = (ComponentGroup)VectorComponentSerializer.Clone(group);
            transform.SetChildren([]);
            foreach (var child in children)
            {
                var data = child.MetaData!;
                var transforms = data.TryGetValue(VectorComponentClip.TransformsKey, out var existing)
                    ? VectorComponentSerializer.Read(new Dictionary<string, object> { [VectorComponentSerializer.ComponentsKey] = existing }) : [];
                transforms.Add(transform);
                data[VectorComponentClip.TransformsKey] = VectorComponentSerializer.Serialize(transforms);
                VectorClipEditing.SetDefinition(project, child, VectorComponentSerializer.Read(data), true, this);
            }
        }
        foreach (var child in children)
        {
            child.StartFrame = checked(parent.StartFrame + child.StartFrame);
            float x = (child.TargetX + child.TargetWidth / 2f - viewport[0] - viewport[2] / 2f) * sx;
            float y = (child.TargetY + child.TargetHeight / 2f - viewport[1] - viewport[3] / 2f) * sy;
            float rotation = timedGroup ? group.Parameters.GetFloat("Rotation", 0) + VectorComponentClip.ReadNumber(parent.MetaData!, VectorComponentClip.RotationKey, 0) : VectorComponentClip.ReadNumber(parent.MetaData!, VectorComponentClip.RotationKey, 0);
            child.TargetWidth = Math.Max(1, (int)Math.Round(child.TargetWidth * sx));
            child.TargetHeight = Math.Max(1, (int)Math.Round(child.TargetHeight * sy));
            child.TargetX = (int)Math.Round(parent.TargetX + parent.TargetWidth / 2f + x * MathF.Cos(rotation) - y * MathF.Sin(rotation) - child.TargetWidth / 2f);
            child.TargetY = (int)Math.Round(parent.TargetY + parent.TargetHeight / 2f + x * MathF.Sin(rotation) + y * MathF.Cos(rotation) - child.TargetHeight / 2f);
            child.MetaData ??= new();
            if (rotation != 0) child.MetaData[VectorComponentClip.RotationKey] = VectorComponentClip.ReadNumber(child.MetaData, VectorComponentClip.RotationKey, 0) + rotation;
        }
        if (children.Count == 0) throw new InvalidOperationException("Vector group has no visible children.");
        return children;
    }

    public DraftStructureJSON DetachProjectReference(ClipDraftDTO clip, ProjectJSONStructure project, string root)
    {
        if (!Ensured()) throw new InvalidOperationException("The project reference runtime is unavailable.");
        return ProjectReferenceEditing.Detach(clip, project, root);
    }
}
