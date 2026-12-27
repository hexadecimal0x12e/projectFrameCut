using projectFrameCut.Render.Contracts;

namespace projectFrameCut.PowerShell;

internal sealed partial class ProjectSession
{
    private object InvokeEffectStepDebug()
    {
        var sessionId = _connection.EnsureRenderSession(_token);
        var document = Document;
        var clipId = G("ClipId");
        var clip = document.RequireClip(clipId);

        uint frameIndex = Has("FrameIndex")
            ? U("FrameIndex")
            : ProjectDocument.GetUInt(clip, "StartFrame");

        var builtInSources = ProjectDocument.GetArray(_p, "BuiltInSources")?
            .Select(ProjectDocument.AsString)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToList() ?? [];

        var request = new EffectBindingPreviewRequest
        {
            SessionId = sessionId,
            ClipId = clipId,
            TimelineJson = "",
            FrameIndex = frameIndex,
            Width = I("WidthPixels", document.ProjectWidth()),
            Height = I("HeightPixels", document.ProjectHeight()),
            ProjectWidth = document.ProjectWidth(),
            ProjectHeight = document.ProjectHeight(),
            Stage = StageValue(S("Stage")),
            RecordSteps = true,
            BuiltInSources = builtInSources,
            MaxPreviewDimension = Has("MaxPreviewDimension") ? I("MaxPreviewDimension") : 512,
        };

        var response = _connection.Render.RenderEffectBindingPreviewAsync(request, _token).AsTask().GetAwaiter().GetResult();

        bool includePngBytes = B("IncludePngBytes");
        bool includeAudioBytes = B("IncludeAudioBytes");
        string? outputDir = S("OutputDirectory");

        static bool HasMedia(EffectBindingPreviewValue v) =>
            v.Png is { Length: > 0 } || v.AudioWav is { Length: > 0 };

        bool hasAnyMedia = response.Sources.Values.Any(HasMedia)
            || response.Steps.Any(s => s.Inputs.Values.Any(HasMedia) || s.Outputs.Values.Any(HasMedia));

        if (hasAnyMedia)
        {
            outputDir = string.IsNullOrWhiteSpace(outputDir)
                ? Path.Combine(Path.GetTempPath(), "projectFrameCut.PowerShell", "stepdebug", Guid.NewGuid().ToString("N"))
                : Path.GetFullPath(outputDir);
            Directory.CreateDirectory(outputDir);
        }

        object FormatValue(string prefix, string key, EffectBindingPreviewValue val)
        {
            string? imagePath = null;
            if (val.Png is { Length: > 0 } && !string.IsNullOrWhiteSpace(outputDir))
            {
                string safeName = SanitizeFileSegment($"{prefix}_{key}");
                imagePath = Path.Combine(outputDir, safeName + ".png");
                File.WriteAllBytes(imagePath, val.Png);
            }
            string? audioPath = null;
            if (val.AudioWav is { Length: > 0 } && !string.IsNullOrWhiteSpace(outputDir))
            {
                string safeName = SanitizeFileSegment($"{prefix}_{key}");
                audioPath = Path.Combine(outputDir, safeName + ".wav");
                File.WriteAllBytes(audioPath, val.AudioWav);
            }
            object? parsedValue = ParseTryoutJsonValue(val.JsonValue);
            return new
            {
                FieldId = key,
                val.FieldType,
                val.ValueKind,
                val.Text,
                Value = parsedValue,
                val.JsonValue,
                ImagePath = imagePath,
                AudioPath = audioPath,
                val.ImageWidth,
                val.ImageHeight,
                val.Inactive,
                val.IsVector,
                val.Error,
                val.SourceId,
                Png = includePngBytes ? val.Png : null,
                AudioWav = includeAudioBytes ? val.AudioWav : null,
            };
        }

        var sources = response.Sources.ToDictionary(
            p => p.Key,
            p => FormatValue("src", p.Key, p.Value),
            StringComparer.Ordinal);

        var steps = response.Steps.Select((step, idx) =>
        {
            string stepPrefix = $"step{idx}_{SanitizeFileSegment(string.IsNullOrWhiteSpace(step.TypeName) ? step.ProviderId.ToString("N")[..8] : step.TypeName)}";
            return new
            {
                StepIndex = idx,
                step.ProviderId,
                step.NodeId,
                step.TypeName,
                step.DisplayName,
                step.Stage,
                step.Inactive,
                step.Error,
                Inputs = step.Inputs.ToDictionary(
                    p => p.Key,
                    p => FormatValue($"{stepPrefix}_in", p.Key, p.Value),
                    StringComparer.Ordinal),
                Outputs = step.Outputs.ToDictionary(
                    p => p.Key,
                    p => FormatValue($"{stepPrefix}_out", p.Key, p.Value),
                    StringComparer.Ordinal),
            };
        }).ToArray();

        return new
        {
            Success = string.IsNullOrWhiteSpace(response.Error),
            ClipId = clipId,
            Stage = response.Stage,
            FrameIndex = response.FrameIndex,
            WidthPixels = request.Width,
            HeightPixels = request.Height,
            response.ElapsedMilliseconds,
            response.Error,
            OutputDirectory = outputDir,
            Diagnostics = response.Diagnostics.Select(d => new { d.ProviderId, d.FieldId, d.Message }).ToArray(),
            Sources = sources,
            Steps = steps,
        };
    }
}
