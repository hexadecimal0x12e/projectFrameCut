using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.PowerShell;

internal sealed partial class ProjectSession
{
    private object InvokeEffectTryout()
    {
        var sessionId = _connection.EnsureRenderSession(_token);
        var document = Document;

        string typeName = "";
        string providerJson = "";
        uint clipDuration = 300;
        if (Has("ClipId") && Has("ProviderId"))
        {
            var clip = document.RequireClip(G("ClipId"));
            var provider = FindProvider(clip, G("ProviderId"))
                ?? throw new KeyNotFoundException("Effect provider not found on the specified clip.");
            typeName = ProjectDocument.GetString(provider, "TypeName") ?? "";
            providerJson = provider.ToJsonString(ProjectDocument.Options);
            clipDuration = Math.Max(1u, ProjectDocument.GetUInt(clip, "Duration", 300));
        }
        else
        {
            typeName = ReqS("TypeName");
        }

        var inputs = new Dictionary<string, EffectTryoutInput>(StringComparer.Ordinal);
        if (ProjectDocument.GetObject(_p, "Inputs") is { } inputObject)
        {
            foreach (var (key, node) in inputObject)
                inputs[key] = ParseTryoutInput(node);
        }

        var request = new EffectTryoutRequest
        {
            SessionId = sessionId,
            TypeName = typeName,
            ProviderJson = providerJson,
            Stage = Has("Stage") ? StageValue(S("Stage")) : null,
            ImplementType = Has("ImplementType") ? ParseImplementType(S("ImplementType")!) : null,
            Inputs = inputs,
            FrameIndex = U("FrameIndex"),
            Progress = (float)D("Progress", 0.5),
            Width = I("WidthPixels", 512),
            Height = I("HeightPixels", 512),
            ProjectWidth = document.ProjectWidth(),
            ProjectHeight = document.ProjectHeight(),
            MaxPreviewDimension = I("MaxPreviewDimension", 1024),
            TotalProjectFrames = Math.Max(1u, document.RenderDuration()),
            ClipDuration = clipDuration,
        };

        var response = _connection.Render.RenderEffectTryoutAsync(request, _token).AsTask().GetAwaiter().GetResult();

        bool includePngBytes = B("IncludePngBytes");
        string? outputDir = S("OutputDirectory");
        bool hasAnyPng = response.Outputs.Values.Any(v => v.Png is { Length: > 0 })
            || response.Inputs.Values.Any(v => v.Png is { Length: > 0 });
        if (hasAnyPng)
        {
            outputDir = string.IsNullOrWhiteSpace(outputDir)
                ? Path.Combine(Path.GetTempPath(), "projectFrameCut.PowerShell", "tryout", Guid.NewGuid().ToString("N"))
                : Path.GetFullPath(outputDir);
            Directory.CreateDirectory(outputDir);
        }

        object FormatValue(string prefix, string key, EffectTryoutOutputValue val)
        {
            string? imagePath = null;
            if (val.Png is { Length: > 0 } && !string.IsNullOrWhiteSpace(outputDir))
            {
                string safeName = SanitizeFileSegment($"{prefix}_{key}");
                imagePath = Path.Combine(outputDir, safeName + ".png");
                File.WriteAllBytes(imagePath, val.Png);
            }
            object? parsedValue = ParseTryoutJsonValue(val.JsonValue);
            return new
            {
                val.FieldId,
                val.DisplayName,
                val.FieldType,
                val.ValueKind,
                val.Text,
                Value = parsedValue,
                val.JsonValue,
                ImagePath = imagePath,
                val.ImageWidth,
                val.ImageHeight,
                val.Inactive,
                val.IsVector,
                val.Error,
                Png = includePngBytes ? val.Png : null,
            };
        }

        var outputList = response.Outputs.Select(p => FormatValue("out", p.Key, p.Value)).ToArray();
        var outputMap = response.Outputs.ToDictionary(p => p.Key, p => FormatValue("out", p.Key, p.Value), StringComparer.Ordinal);
        var inputMap = response.Inputs.ToDictionary(p => p.Key, p => FormatValue("in", p.Key, p.Value), StringComparer.Ordinal);

        return new
        {
            response.Success,
            response.TypeName,
            response.ProviderName,
            response.Stage,
            response.ImplementType,
            SupportedImplementTypes = response.SupportedImplementTypes.ToArray(),
            response.ElapsedMilliseconds,
            response.Error,
            OutputDirectory = outputDir,
            Diagnostics = response.Diagnostics.Select(d => new { d.ProviderId, d.FieldId, d.Message }).ToArray(),
            InputPorts = response.InputPorts.Select(p => new { p.FieldId, p.DisplayName, p.FieldType, p.DefaultValue, p.IsRequired, p.TypeContractId }).ToArray(),
            OutputPorts = response.OutputPorts.Select(p => new { p.FieldId, p.DisplayName, p.FieldType, p.TypeContractId }).ToArray(),
            Inputs = inputMap,
            Outputs = outputList,
            OutputMap = outputMap,
        };
    }

    private EffectTryoutInput ParseTryoutInput(JsonNode? node)
    {
        if (node is null) return new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, JsonValue = "null" };

        if (node is JsonObject obj)
        {
            // Support rich input descriptors: @{ Kind = 'PictureFile'; FilePath = ... } or shorthand keys.
            bool looksLikeDescriptor = obj.ContainsKey("Kind") || obj.ContainsKey("FilePath") || obj.ContainsKey("Path")
                || obj.ContainsKey("Pattern") || obj.ContainsKey("Color") || obj.ContainsKey("ClipId")
                || obj.ContainsKey("TextValue") || obj.ContainsKey("JsonValue") || obj.ContainsKey("FieldTypeHint")
                || obj.ContainsKey("CustomContractId");

            if (!looksLikeDescriptor)
            {
                return new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.Value,
                    JsonValue = obj.ToJsonString(ProjectDocument.Options),
                };
            }

            var kindText = ProjectDocument.GetString(obj, "Kind");
            EffectTryoutInputKind kind;
            if (!string.IsNullOrWhiteSpace(kindText))
            {
                if (!Enum.TryParse<EffectTryoutInputKind>(kindText, ignoreCase: true, out kind))
                    throw new ArgumentException($"Unknown EffectTryoutInputKind '{kindText}'.");
            }
            else if (obj.ContainsKey("ClipId")) kind = EffectTryoutInputKind.ClipFrame;
            else if (obj.ContainsKey("FilePath") || obj.ContainsKey("Path")) kind = EffectTryoutInputKind.PictureFile;
            else if (obj.ContainsKey("Pattern")) kind = EffectTryoutInputKind.PicturePattern;
            else if (obj.ContainsKey("Color")) kind = EffectTryoutInputKind.PictureSolidColor;
            else kind = EffectTryoutInputKind.Value;

            string textValue = ProjectDocument.GetString(obj, "TextValue")
                ?? ProjectDocument.GetString(obj, "FilePath")
                ?? ProjectDocument.GetString(obj, "Path")
                ?? ProjectDocument.GetString(obj, "Pattern")
                ?? ProjectDocument.GetString(obj, "Color")
                ?? "";
            string jsonValue = ProjectDocument.GetString(obj, "JsonValue") ?? "";
            if (string.IsNullOrWhiteSpace(jsonValue) && obj.TryGetPropertyValue("Value", out var valNode) && valNode is not null)
            {
                if (valNode is JsonValue jv && jv.TryGetValue<string>(out var s))
                    textValue = string.IsNullOrEmpty(textValue) ? s : textValue;
                else
                    jsonValue = valNode.ToJsonString(ProjectDocument.Options);
            }

            byte[] binary = [];
            if (kind == EffectTryoutInputKind.PictureFile && !string.IsNullOrWhiteSpace(textValue) && !textValue.StartsWith('$'))
            {
                var fullPath = Path.GetFullPath(textValue);
                if (_connection.IsRemote && File.Exists(fullPath))
                {
                    kind = EffectTryoutInputKind.PicturePng;
                    binary = File.ReadAllBytes(fullPath);
                    textValue = "";
                }
                else
                {
                    textValue = fullPath;
                }
            }

            int fieldTypeHint = 0;
            if (obj.TryGetPropertyValue("FieldTypeHint", out var hintNode) && hintNode is not null)
                fieldTypeHint = ParseFieldTypeHint(hintNode);

            return new EffectTryoutInput
            {
                Kind = kind,
                TextValue = textValue,
                JsonValue = jsonValue,
                BinaryData = binary,
                Width = ProjectDocument.GetInt(obj, "Width", 0),
                Height = ProjectDocument.GetInt(obj, "Height", 0),
                ClipId = obj.ContainsKey("ClipId") ? ProjectDocument.GetGuid(obj, "ClipId") : Guid.Empty,
                FrameIndex = obj.ContainsKey("FrameIndex") ? ProjectDocument.GetUInt(obj, "FrameIndex") : 0u,
                FieldTypeHint = fieldTypeHint,
                CustomContractId = ProjectDocument.GetString(obj, "CustomContractId"),
            };
        }

        if (node is JsonValue scalar && scalar.TryGetValue<string>(out var strVal))
        {
            return new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, TextValue = strVal };
        }

        return new EffectTryoutInput
        {
            Kind = EffectTryoutInputKind.Value,
            JsonValue = node.ToJsonString(ProjectDocument.Options),
        };
    }

    private static int ParseImplementType(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric)) return numeric;
        return value.Trim().ToLowerInvariant() switch
        {
            "none" => -1,
            "notspecified" or "auto" => 0,
            "ipicture" => 1,
            "imagesharp_deprecated" => 2,
            "hwacceleration" => 3,
            "custom1" => 4,
            "custom2" => 5,
            "custom3" => 6,
            "custom4" => 7,
            "custom5" => 8,
            "staticorhalfdynamicvalueprovider" => 9,
            "fulldynamicvalueprovider" => 10,
            _ => throw new ArgumentException($"Unknown EffectImplementType '{value}'."),
        };
    }

    private static int ParseFieldTypeHint(JsonNode node)
    {
        if (node is JsonValue v && v.TryGetValue<int>(out var i)) return i;
        var text = ProjectDocument.AsString(node) ?? "";
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return text.Trim().ToLowerInvariant() switch
        {
            "ipicture" or "picture" => 1 << 1,
            "integer" or "int" => 1 << 2,
            "unsignedinteger" or "uint" => 1 << 3,
            "long" => 1 << 4,
            "unsignedlong" or "ulong" => 1 << 5,
            "numeric" or "float" or "double" => 1 << 6,
            "string" => 1 << 7,
            "boolean" or "bool" => 1 << 8,
            "color" => 1 << 9,
            "size" => 1 << 10,
            "position" => 1 << 11,
            "sizeandposition" => (1 << 10) | (1 << 11),
            "vectorpicture" or "vector" => (1 << 1) | (1 << 13),
            "audiosample" or "audio" => 1 << 15,
            "speedvariance" or "speed" => 1 << 26,
            _ => throw new ArgumentException($"Unknown FieldTypeHint '{text}'."),
        };
    }

    private static object? ParseTryoutJsonValue(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return ProjectDocument.ReadNode(JsonNode.Parse(json));
        }
        catch
        {
            return json;
        }
    }

    private static string SanitizeFileSegment(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        var text = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(text) ? "output" : text;
    }
}
