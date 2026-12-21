using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Effect;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

namespace projectFrameCut.Render.Effect;

public sealed class ResizeEffect : INormalEffect
{
    public bool IsDeterministic => true;
    public bool IsFrameIndependent => true;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public string Name { get; set; } = "Resize";
    public string Id { get; set; } = string.Empty;
    public string? BindedEffectProvidingSystemID { get; set; }
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public string TypeName => "Resize";
    public EffectImplementType ImplementType => EffectImplementType.IPicture;
    public bool IsReorderable => true;
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();

    public IEffect WithParameters(Dictionary<string, object> parameters) => new ResizeEffect { Parameters = parameters };

    public IPicture Render(IPicture source, int targetWidth, int targetHeight)
    {
        int width = DynamicParam.Resolve(Parameters.GetValueOrDefault("Width"), 1920);
        int height = DynamicParam.Resolve(Parameters.GetValueOrDefault("Height"), 1080);
        bool preserve = DynamicParam.Resolve(Parameters.GetValueOrDefault("PreserveAspectRatio"), true);
        if (RelativeWidth > 0 && RelativeHeight > 0 && (RelativeWidth != targetWidth || RelativeHeight != targetHeight))
        {
            width = (int)Math.Round((double)width * targetWidth / RelativeWidth, MidpointRounding.AwayFromZero);
            height = (int)Math.Round((double)height * targetHeight / RelativeHeight, MidpointRounding.AwayFromZero);
        }
        return new EffectPictureResizer(EffectImplementType.IPicture).Resize(source, Math.Max(1, width), Math.Max(1, height), preserve);
    }
}

public sealed class RotateEffect : INormalEffect
{
    public bool IsDeterministic => true;
    public bool IsFrameIndependent => true;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public string Name { get; set; } = "Rotate";
    public string Id { get; set; } = string.Empty;
    public string? BindedEffectProvidingSystemID { get; set; }
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public string TypeName => "Rotate";
    public EffectImplementType ImplementType => EffectImplementType.IPicture;
    public bool IsReorderable => true;
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();

    public IEffect WithParameters(Dictionary<string, object> parameters) => new RotateEffect { Parameters = parameters };

    public IPicture Render(IPicture source, int targetWidth, int targetHeight) =>
        projectFrameCut.Drawing.Effect.RotationEffect.Process(source,
            DynamicParam.Resolve(Parameters.GetValueOrDefault("Angle"), 0f), false);
}

public sealed class PlaceEffect : INormalEffect
{
    public bool IsDeterministic => true;
    public bool IsFrameIndependent => true;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public string Name { get; set; } = "Place";
    public string Id { get; set; } = string.Empty;
    public string? BindedEffectProvidingSystemID { get; set; }
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public string TypeName => "Place";
    public EffectImplementType ImplementType => EffectImplementType.IPicture;
    public bool IsReorderable => true;
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();

    public IEffect WithParameters(Dictionary<string, object> parameters) => new PlaceEffect { Parameters = parameters };

    public IPicture Render(IPicture source, int targetWidth, int targetHeight)
    {
        int x = DynamicParam.Resolve(Parameters.GetValueOrDefault("TargetX"), 0);
        int y = DynamicParam.Resolve(Parameters.GetValueOrDefault("TargetY"), 0);
        int width = DynamicParam.Resolve(Parameters.GetValueOrDefault("TargetWidth"), targetWidth);
        int height = DynamicParam.Resolve(Parameters.GetValueOrDefault("TargetHeight"), targetHeight);
        if (RelativeWidth > 0 && RelativeHeight > 0 && (RelativeWidth != targetWidth || RelativeHeight != targetHeight))
        {
            x = (int)Math.Round((double)x * targetWidth / RelativeWidth);
            y = (int)Math.Round((double)y * targetHeight / RelativeHeight);
            width = (int)Math.Round((double)width * targetWidth / RelativeWidth);
            height = (int)Math.Round((double)height * targetHeight / RelativeHeight);
        }
        return projectFrameCut.Drawing.Effect.PlaceEffect.Process(source, x, y, Math.Max(1, width), Math.Max(1, height));
    }
}

public sealed class ResizeEffectProvider : EffectProviderBase
{
    public ResizeEffectProvider() { Name = "Resize"; SetField("Width", 1920); SetField("Height", 1080); SetField("PreserveAspectRatio", true); }
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public override string TypeName => "Resize";
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public override EffectType TypeOfEffect => EffectType.NormalEffect;
    public override EffectTarget Target => EffectTarget.Video;
    public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Render];
    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
        [Field("Width", EffectArgumentFieldType.Integer, "1920", min: "1"), Field("Height", EffectArgumentFieldType.Integer, "1080", min: "1"), Field("PreserveAspectRatio", EffectArgumentFieldType.Boolean, "true")];
    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.IPicture];
}

public sealed class RotateEffectProvider : EffectProviderBase
{
    public RotateEffectProvider() { Name = "Rotate"; SetField("Angle", 0f); }
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public override string TypeName => "Rotate";
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public override EffectType TypeOfEffect => EffectType.NormalEffect;
    public override EffectTarget Target => EffectTarget.Video;
    public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Render];
    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [Field("Angle", EffectArgumentFieldType.Numeric, "0")];
    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.IPicture];
}

public sealed class PlaceEffectProvider : EffectProviderBase
{
    public PlaceEffectProvider() { Name = "Place"; SetField("TargetX", 0); SetField("TargetY", 0); SetField("TargetWidth", 1920); SetField("TargetHeight", 1080); }
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public override string TypeName => "Place";
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public override EffectType TypeOfEffect => EffectType.NormalEffect;
    public override EffectTarget Target => EffectTarget.Video;
    public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Render];
    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
        [Field("TargetX", EffectArgumentFieldType.Integer, "0"), Field("TargetY", EffectArgumentFieldType.Integer, "0"), Field("TargetWidth", EffectArgumentFieldType.Integer, "1920", min: "1"), Field("TargetHeight", EffectArgumentFieldType.Integer, "1080", min: "1")];
    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.IPicture];
}
